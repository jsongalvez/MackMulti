using BanchoSharp.Interfaces;
using MackMultiBot.Database.Databases;
using MackMultiBot.Interfaces;
using MackMultiBot.Logging;
using MackMultiBot.Services;
using System.Reflection;

namespace MackMultiBot
{
	public class CommandProcessor(Bot bot)
	{
		readonly Dictionary<string, MethodInfo> _commandMethods = new();
		List<ICommand> _commands = [];

		public void Start()
		{
			RegisterCommands();

			bot.BanchoConnection.MessageHandler.OnMessageReceived += OnMessageReceived;
			bot.BanchoConnection.MessageHandler.OnMessageSent += OnMessageSent;
		}

		public void Stop()
		{
			bot.BanchoConnection.MessageHandler.OnMessageReceived -= OnMessageReceived;
			_commandMethods.Clear();
			_commands.Clear();
		}

		private void RegisterCommands()
		{
			Logger.Log(LogLevel.Trace, "CommandProcessor: Registering commands...");

			var commands = AppDomain.CurrentDomain
				.GetAssemblies()
				.SelectMany(s => s.GetTypes())
				.Where(p => typeof(ICommand).IsAssignableFrom(p) && p.IsClass)
				.ToList();

			foreach (var commandType in commands)
			{
				var command = Activator.CreateInstance(commandType);

				if (command == null)
				{
					Logger.Log(LogLevel.Warn, $"CommandProcessor: Failed to create instance of command {commandType}");
					continue;
				}

				Logger.Log(LogLevel.Info, $"CommandProcessor: Registered command {commandType}");

				_commands.Add((ICommand)command);
			}
		}

		async void OnMessageReceived(IPrivateIrcMessage message)
		{
			var content = message.Content.Trim();
			if (content.Equals("!mp start", StringComparison.OrdinalIgnoreCase))
				content = "!start";
			else if (content.StartsWith("!mp start ", StringComparison.OrdinalIgnoreCase))
				content = "!start" + content["!mp start".Length..];

			if (message.IsBanchoBotMessage || !content.StartsWith("!") || content.StartsWith("!mp", StringComparison.OrdinalIgnoreCase) || content.StartsWith("!roll", StringComparison.OrdinalIgnoreCase))
				return;

			if (message.IsDirect && content.Equals("!join", StringComparison.OrdinalIgnoreCase))
			{
				var link = LobbyJoinLink.ForPublicLobby(bot.Lobby);
				bot.BanchoConnection.MessageHandler.SendMessage(message.Sender, link ?? "No public lobby is available right now.");
				return;
			}

			string[] args = content.Split(' ', StringSplitOptions.RemoveEmptyEntries);
			var command = _commands.FirstOrDefault(x => x.Command.ToLower() == args[0][1..].ToLower() || x.Aliases?.Contains(args[0][1..].ToLower()) == true);

			// Command exists?
			if (command == null)
				return;

			// Direct message?
			if (message.IsDirect && !command.IsGlobal)
			{
				bot.BanchoConnection.MessageHandler.SendMessage(message.Sender, $"Command '{args[0][1..]}' is not allowed to be executed outside of multiplayer lobby.");
				return;
			}

			// Argument amount?
			if (args.Length - 1 < command.MinimumArguments)
			{
				bot.BanchoConnection.MessageHandler.SendMessage(message.IsDirect ? message.Sender : message.Recipient, $"Insufficient argument amount, command usage: " + command.Usage);
				return;
			}


			// Admin Check
			await using var userDb = new UserDb();
			var user = await userDb.FindOrCreateUser(message.Sender);

			if (command.AdminCommand && !user.IsAdmin)
			{
				bot.BanchoConnection.MessageHandler.SendMessage(message.IsDirect ? message.Sender : message.Recipient, $"Insufficient permissions to execute command '{command.Command}'");
				return;
			}

			var commandContext = new CommandContext(message, args.Skip(1).ToArray(), bot, command, user);

			// Execute the command in the context of a multiplayer lobby
			if (bot.Lobby?.MultiplayerLobby == null || bot.Lobby.MultiplayerLobby.ChannelName != message.Recipient || bot.Lobby.BehaviorEventProcessor == null)
				return;

			commandContext.Lobby = bot.Lobby;
			commandContext.Player = (BanchoSharp.Multiplayer.MultiplayerPlayer?)bot.Lobby.MultiplayerLobby.Players.FirstOrDefault(x => x.Name.ToIrcNameFormat() == message.Sender.ToIrcNameFormat());

			// If the player is in the lobby, retrieve the user from the database with that name instead
			// because the IRC username may change spaces to underscores and crap, and I don't think
			// there's a good way to handle that, since what if the name actually contains an "_"?
			if (commandContext.Player?.Name != null)
			{
				commandContext.User = await userDb.FindOrCreateUser(commandContext.Player!.Name);
			}

			try
			{
				await bot.Lobby.BehaviorEventProcessor.OnCommandExecuted(command.Command, commandContext);
			}
			catch (Exception e)
			{
				Logger.Log(LogLevel.Error, $"CommandProcessor: Error executing command {command.Command} in lobby {bot.Lobby.MultiplayerLobby.ChannelName} | Exception: {e}");
			}
		}

		async void OnMessageSent(IPrivateIrcMessage message)
		{
			if (message.IsBanchoBotMessage || !message.Content.StartsWith("!") || message.Content.StartsWith("!mp") || message.Content.StartsWith("!roll"))
				return;

			string[] args = message.Content.Split(' ');
			var command = _commands.FirstOrDefault(x => x.Command.ToLower() == args[0][1..].ToLower() || x.Aliases?.Contains(args[0][1..].ToLower()) == true);

			// Command exists?
			if (command == null)
				return;

			// Direct message?
			if (message.IsDirect && !command.IsGlobal)
			{
				bot.BanchoConnection.MessageHandler.SendMessage(message.Sender, $"Command '{args[0][1..]}' is not allowed to be executed outside of multiplayer lobby.");
				return;
			}

			// Argument amount?
			if (args.Length - 1 < command.MinimumArguments)
			{
				bot.BanchoConnection.MessageHandler.SendMessage(message.Recipient, $"Insufficient argument amount, command usage: " + command.Usage);
				return;
			}

			// Admin Check
			await using var userDb = new UserDb();
			var user = await userDb.FindOrCreateUser(message.Sender);

			if (command.AdminCommand && !user.IsAdmin)
			{
				bot.BanchoConnection.MessageHandler.SendMessage(message.Recipient, $"Insufficient permissions to execute command '{command.Command}'");
				return;
			}

			var commandContext = new CommandContext(message, args.Skip(1).ToArray(), bot, command, user);

			// Execute the command in the context of a multiplayer lobby
			if (bot.Lobby?.MultiplayerLobby == null || bot.Lobby.MultiplayerLobby.ChannelName != message.Recipient || bot.Lobby.BehaviorEventProcessor == null)
				return;

			commandContext.Lobby = bot.Lobby;
			commandContext.Player = (BanchoSharp.Multiplayer.MultiplayerPlayer?)bot.Lobby.MultiplayerLobby.Players.FirstOrDefault(x => x.Name.ToIrcNameFormat() == message.Sender.ToIrcNameFormat());

			if (commandContext.Player?.Name != null)
				commandContext.User = await userDb.FindOrCreateUser(commandContext.Player.Name);

			try
			{
				await bot.Lobby.BehaviorEventProcessor.OnCommandExecuted(command.Command, commandContext);
			}
			catch (Exception e)
			{
				Logger.Log(LogLevel.Error, $"CommandProcessor: Error executing command {command.Command} in lobby {bot.Lobby.MultiplayerLobby.ChannelName} | Exception: {e}");
			}
		}
	}
}

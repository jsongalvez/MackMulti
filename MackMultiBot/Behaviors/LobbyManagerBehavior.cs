using BanchoSharp.Interfaces;
using BanchoSharp.Multiplayer;
using MackMultiBot.Behaviors.Data;
using MackMultiBot.Database;
using MackMultiBot.Database.Databases;
using MackMultiBot.Database.Entities;
using MackMultiBot.Interfaces;
using MackMultiBot.Logging;
using System.Net.Http.Headers;
using System.Text.Json;

namespace MackMultiBot.Behaviors
{
	public class LobbyManagerBehavior(BehaviorEventContext context) : IBehavior, IBehaviorDataConsumer
	{
		static readonly HttpClient MatchNameHttpClient = new() { Timeout = TimeSpan.FromSeconds(5) };

		readonly BehaviorDataProvider<LobbyManagerBehaviorData> _dataProvider = new(context.Lobby);
		private LobbyManagerBehaviorData Data => _dataProvider.Data;

		public async Task SaveData() => await _dataProvider.SaveData();

		#region Command Events

		// Very ugly at the moment, but that's alright. Will rework once a timer system is in place.
		[BotEvent(BotEventType.Command, "close")]
		public async Task CloseLobby(CommandContext commandContext)
		{
			// Remove instance from lobby database
			await using var databaseCtx = new BotDatabaseContext();

			if (context?.Lobby?.MultiplayerLobby == null)
			{
				Logger.Log(LogLevel.Warn, "LobbyManagerBehavior: No lobby found during lobby closing sequence.");
				return;
			}

			commandContext.Reply("!mp clearhost");
			commandContext.Reply("!mp password v27B62yE6"); // Random letters :)

			foreach (IMultiplayerPlayer player in context.Lobby.MultiplayerLobby.Players)
			{
				commandContext.Reply($"!mp kick {(player.Id != null ? "#" + player.Id : player.Name.ToIrcNameFormat())}");
			}

			await Task.Delay(10000);

			databaseCtx.LobbyInstances.Remove(databaseCtx.LobbyInstances.First());
			databaseCtx.LobbyBehaviorData.RemoveRange(databaseCtx.LobbyBehaviorData);

			await databaseCtx.SaveChangesAsync();

			commandContext.Reply("!mp close");
		}

		[BotEvent(BotEventType.Command, "mplink")]
		public void OnMpLinkCommand(CommandContext commandContext)
		{
			if (commandContext.Lobby?.MultiplayerLobby == null)
			{
				Logger.Log(LogLevel.Warn, "LobbyManagerBehavior: No lobby found while executing mplink command");
				return;
			}

			commandContext.Reply($"Match history available [https://osu.ppy.sh/mp/{commandContext.Lobby.MultiplayerLobby.Id} here]");
		}

		[BotEvent(BotEventType.Command, "help")]
		public void OnHelpCommand(CommandContext commandContext)
		{
			commandContext.Reply($"All available commands can be found [https://github.com/jsongalvez/MackMulti/blob/main/COMMANDS.md here]");
		}

		[BotEvent(BotEventType.Command, "kick")]
		public void OnKickCommand(CommandContext commandContext)
		{
			if (!commandContext.User.IsAdmin)
				return;

			if (!string.IsNullOrEmpty(commandContext.Args[0]))
			{
				Logger.Log(LogLevel.Info, $"LobbyManagerBehavior: Lobby Administrator {commandContext.Player?.Name} attempting to kick player {commandContext.Args[0]}");
				commandContext.Reply($"!mp kick {commandContext.Args[0].ToIrcNameFormat()}");
			}
		}

		#endregion

		#region Bancho Events

		[BotEvent(BotEventType.Initialize)]
		public void OnInitialize()
		{
			if (Data.IsFreshInstance)
			{
				if (string.IsNullOrEmpty(context.Lobby.LobbyConfiguration.Password))
					context.SendMessage("!mp password ");

				OnMatchFinished(); // Ensures room config
				Data.IsFreshInstance = false;
				return;
			}

			context.SendMessage("!mp settings");
		}

		[BotEvent(BotEventType.MatchFinished)]
		public async void OnMatchFinished()
		{
			// Artificial delay, hoping this fixes the issue where settings are sometimes set to for example !mp password PRIVMSG!mp password e and so on
			await EnsureRoomNameAsync(context.Lobby.LobbyConfiguration);
			await Task.Delay(50);
			EnsureRoomPassword(context.Lobby.LobbyConfiguration);
			await Task.Delay(50);
			EnsureMatchMods(context.Lobby.LobbyConfiguration);
		}

		[BotEvent(BotEventType.MatchStarted)]
		public void OnMatchStarted()
		{
			context.Lobby.VoteHandler?.FindOrCreateVote("start", "Start the match").Abort();
		}

		#endregion

		#region Lobby Management

		async Task EnsureRoomNameAsync(LobbyConfiguration configuration)
		{
			string? liveName = await FetchLiveRoomNameAsync(context.MultiplayerLobby.Id);
			string currentName = liveName ?? context.MultiplayerLobby.Name;

			if (currentName == configuration.Name)
				return;

			context.SendMessage($"!mp name {configuration.Name}");
		}

		static async Task<string?> FetchLiveRoomNameAsync(long matchId)
		{
			try
			{
				using var request = new HttpRequestMessage(HttpMethod.Get, $"https://osu.ppy.sh/community/matches/{matchId}?limit=1");
				request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

				using var response = await MatchNameHttpClient.SendAsync(request);
				if (!response.IsSuccessStatusCode)
					return null;

				await using var stream = await response.Content.ReadAsStreamAsync();
				using var doc = await JsonDocument.ParseAsync(stream);
				if (doc.RootElement.TryGetProperty("match", out var match) &&
					match.TryGetProperty("name", out var nameProp))
					return nameProp.GetString();
			}
			catch (Exception e)
			{
				Logger.Log(LogLevel.Warn, $"LobbyManagerBehavior: Failed to fetch live room name for match {matchId}: {e.Message}");
			}

			return null;
		}

		void EnsureRoomPassword(LobbyConfiguration configuration)
		{
			if (string.IsNullOrEmpty(configuration.Password))
				return;

			context.SendMessage($"!mp password {configuration.Password}");
		}

		[BotEvent(BotEventType.Command, "enforcemods")]
		public void OnEnforceModsCommand(CommandContext commandContext)
		{
			OnMatchFinished();
		}

		// Stolen from: https://github.com/matte-ek/BanchoMultiplayerBot/tree/master
		void EnsureMatchMods(LobbyConfiguration configuration)
		{
			if (configuration.Mods == null)
			{
				return;
			}

			Mods desiredMods = configuration.Mods.Aggregate<string, Mods>(0, (current, modName) => current | (Mods)Enum.Parse(typeof(Mods), modName));

			if (context.MultiplayerLobby.Mods == desiredMods)
			{
				return;
			}

			var modsCommandNonSpacing = desiredMods.ToAbbreviatedForm(false);

			if (modsCommandNonSpacing == "None")
			{
				if ((desiredMods & Mods.Freemod) != 0)
				{
					context.SendMessage("!mp mods Freemod");
				}

				return;
			}

			context.SendMessage($"!mp mods {GenerateModsCommand(modsCommandNonSpacing)}");
		}

		// Stolen from: https://github.com/matte-ek/BanchoMultiplayerBot/tree/master
		private static string GenerateModsCommand(string modsCommandNonSpacing)
		{
			var modsCommand = "";
			bool newMod = false;

			foreach (var c in modsCommandNonSpacing)
			{
				modsCommand += c;

				if (newMod)
				{
					modsCommand += ' ';
					newMod = false;
					continue;
				}

				newMod = true;
			}

			return modsCommand;
		}

		#endregion

		[BotEvent(BotEventType.TimerFinished, "LobbyWatchTimer")]
		public void OnWatchTimerElapsed()
		{
			BehaviorDataProvider<LobbyWatchBehaviorData> _dataProvider = new(context.Lobby);

			if (context.MultiplayerLobby.MatchInProgress || (DateTime.UtcNow - _dataProvider.Data.RecentEventTime).TotalMinutes < 2.5)
				return;

			OnMatchFinished();
		}
	}
}

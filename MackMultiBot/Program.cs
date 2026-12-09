using MackMultiBot;
using MackMultiBot.Bancho;
using MackMultiBot.Database;
using MackMultiBot.Logging;
using MackMultiBot.Services;
using System.Runtime.InteropServices;

if (OperatingSystem.IsWindows())
	Console.Title = "BotLogger";

Logger.Log(LogLevel.MackMulti, "--------------------------------------------------------------------------------", ConsoleColor.White);
Logger.Log(LogLevel.MackMulti, "    __  ___              __    __  ___        __ __   _ ", ConsoleColor.Green);
Logger.Log(LogLevel.MackMulti, "   /  |/  /____ _ _____ / /__ /  |/  /__  __ / // /_ (_)", ConsoleColor.Green);
Logger.Log(LogLevel.MackMulti, "  / /|_/ // __ `// ___// //_// /|_/ // / / // // __// / ", ConsoleColor.Green);
Logger.Log(LogLevel.MackMulti, " / /  / // /_/ // /__ / ,<  / /  / // /_/ // // /_ / /", ConsoleColor.Green);
Logger.Log(LogLevel.MackMulti, @"/_/  /_/ \__,_/ \___//_/|_|/_/  /_/ \__,_//_/ \__//_/", ConsoleColor.Green);
Logger.Log(LogLevel.MackMulti, "");
Logger.Log(LogLevel.MackMulti, "--------------------------------------------------------------------------------", ConsoleColor.White);
Logger.Log(LogLevel.MackMulti, "Bot Version: v1.1.1", ConsoleColor.DarkCyan);
Logger.Log(LogLevel.MackMulti, "Report any issues you encounter to me through discord @mackosu", ConsoleColor.DarkCyan);
Logger.Log(LogLevel.MackMulti, "--------------------------------------------------------------------------------", ConsoleColor.White);

string configPath = Path.GetFullPath(
	Environment.GetEnvironmentVariable("MACKMULTI_CONFIG")
	?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "../config.txt"));
Logger.Log(LogLevel.MackMulti, $"Reading config file ({configPath})...", ConsoleColor.White);
var config = ConfigReader.ReadConfig(configPath);

Logger.Log(LogLevel.MackMulti, "Initializing database...", ConsoleColor.White);
BotDatabaseContext.ConnectionString = $"Data Source={config.DatabaseDirectory}/data.db";

Logger.Log(LogLevel.MackMulti, "Initializing log file...", ConsoleColor.White);
Logger.LogFilePath = $"{config.LogDirectory}/Log.txt";

if (args.Contains("--check-config"))
{
	await using var db = new BotDatabaseContext();
	bool canConnect = await db.Database.CanConnectAsync();
	Logger.Log(LogLevel.Info, $"Check passed: Lobby='{config.LobbyName}', LimitDifficulty={config.LimitDifficulty}, LimitMapLength={config.LimitMapLength}, Mods=[{string.Join(", ", config.Mods)}], Size={config.Size}, DbCanConnect={canConnect}");
	return;
}

int testTagsIdx = Array.IndexOf(args, "--test-tags");
if (testTagsIdx >= 0 && testTagsIdx + 1 < args.Length)
{
	var tagService = new BeatmapTagService(config.ApiClientId, config.ApiClientSecret);
	foreach (var rawId in args[(testTagsIdx + 1)..])
	{
		if (!int.TryParse(rawId, out int bid))
			continue;
		var res = await tagService.GetBeatmapTagsAsync(bid);
		Console.WriteLine(res == null ? $"[{bid}] null" : $"[{bid}] {BeatmapTagService.FormatTagsReply(res)}");
	}
	return;
}

Logger.Log(LogLevel.MackMulti, "Starting Bot...", ConsoleColor.White);
Logger.Log(LogLevel.MackMulti, "--------------------------------------------------------------------------------", ConsoleColor.White);
Bot Bot = new(config);
await Bot.StartAsync();

using var shutdownCts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
	e.Cancel = true;
	shutdownCts.Cancel();
};
using var sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
{
	ctx.Cancel = true;
	shutdownCts.Cancel();
});

if (!Console.IsInputRedirected)
{
	_ = Task.Run(() =>
	{
		while (!shutdownCts.IsCancellationRequested)
		{
			string? line = Console.ReadLine();
			if (line == null)
				break;
			string message = line.Trim();
			if (!string.IsNullOrEmpty(message) && !string.IsNullOrEmpty(Bot.BanchoConnection.MessageHandler.ChannelId))
				Bot.BanchoConnection.MessageHandler.SendMessage(Bot.BanchoConnection.MessageHandler.ChannelId, message);
		}
	}, shutdownCts.Token);
}

try
{
	await Task.Delay(Timeout.Infinite, shutdownCts.Token);
}
catch (OperationCanceledException)
{
	Logger.Log(LogLevel.Info, "Shutdown signal received, disconnecting from Bancho...");
	await Bot.BanchoConnection.StopAsync();
}
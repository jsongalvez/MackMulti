using MackMultiBot.Behaviors.Data;
using MackMultiBot.Database;
using MackMultiBot.Interfaces;
using MackMultiBot.Logging;
using Microsoft.EntityFrameworkCore;

namespace MackMultiBot.Behaviors
{
	public class LobbyWatchBehavior(BehaviorEventContext context) : IBehavior, IBehaviorDataConsumer
	{
		private readonly BehaviorDataProvider<LobbyWatchBehaviorData> _dataProvider = new(context.Lobby);
		private LobbyWatchBehaviorData Data => _dataProvider.Data;
		public async Task SaveData() => await _dataProvider.SaveData();

		[BotEvent(BotEventType.Initialize)]
		public void OnInitialize()
		{
			Data.RecentEventTime = DateTime.UtcNow;
			context.Lobby.TimerHandler?.FindOrCreateTimer("LobbyWatchTimer").Start(TimeSpan.FromMinutes(5));
		}

		[BotEvent(BotEventType.TimerFinished, "LobbyWatchTimer")]
		public void OnWatchTimerElapsed()
		{
			var lobby = context.Lobby;
			var timers = lobby.TimerHandler;
			timers?.FindOrCreateTimer("LobbyWatchTimer").Start(TimeSpan.FromMinutes(5));

			// Silence warrants a check, never a close. Shutdown drains this event pump, so reconnect off it.
			var room = lobby.MultiplayerLobby;
			var connection = lobby.BanchoConnection;
			var client = connection.BanchoClient;
			if (room == null || timers == null || !connection.IsConnected || client == null ||
				DateTime.UtcNow - Data.RecentEventTime < TimeSpan.FromMinutes(45))
				return;

			_ = Task.Run(async () =>
			{
				try
				{
					using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
					var ended = await lobby.Bot.BeatmapTagService.HasMatchEndedAsync(room.Id, timeout.Token);
					if (ended == null)
						Logger.Log(LogLevel.Warn, $"LobbyWatchBehavior: Could not verify {room.ChannelName}; keeping the room.");
					if (ended != true)
						return;

					// An intentional !close removes the saved room. Never act on a superseded connection or instance.
					await using var db = new BotDatabaseContext();
					if (!await db.LobbyInstances.AnyAsync(x => x.Channel == room.ChannelName, timeout.Token) ||
						lobby.MultiplayerLobby != room || lobby.TimerHandler != timers || lobby.ChannelId != room.ChannelName ||
						!connection.IsConnected || connection.BanchoClient != client || connection.MessageHandler.ChannelId != room.ChannelName)
						return;

					// Match is confirmed ended on osu!; recreate directly rather than rejoining a closed channel cached by BanchoSharp.
					await lobby.ConnectOrCreateAsync(true);
				}
				catch (Exception e)
				{
					Logger.Log(LogLevel.Warn, $"LobbyWatchBehavior: Check or recovery failed for {room.ChannelName}: {e.Message}");
				}
			});
		}

		#region Events

		[BotEvent(BotEventType.PlayerJoined)]
		public void OnPlayerJoined() => Data.RecentEventTime = DateTime.UtcNow;

		[BotEvent(BotEventType.PlayerDisconnected)]
		public void OnPlayerDisconnected() => Data.RecentEventTime = DateTime.UtcNow;

		[BotEvent(BotEventType.MatchFinished)]
		public void OnMatchFinished() => Data.RecentEventTime = DateTime.UtcNow;

		#endregion
	}
}

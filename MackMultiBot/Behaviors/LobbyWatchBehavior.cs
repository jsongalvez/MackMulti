using MackMultiBot.Behaviors.Data;
using MackMultiBot.Database;
using MackMultiBot.Interfaces;
using MackMultiBot.Logging;
using Microsoft.EntityFrameworkCore;

namespace MackMultiBot.Behaviors
{
	public class LobbyWatchBehavior(BehaviorEventContext context) : IBehavior, IBehaviorDataConsumer
	{
		private const string WatchTimerName = "LobbyWatchTimer";
		private const string DisbandCheckTimerName = "LobbyDisbandCheckTimer";
		private static readonly TimeSpan WatchInterval = TimeSpan.FromMinutes(5);
		private static readonly TimeSpan EmptyDisbandLeadTime = TimeSpan.FromMinutes(29);
		private static readonly TimeSpan DisbandPollInterval = TimeSpan.FromSeconds(30);
		private int _checking;

		private readonly BehaviorDataProvider<LobbyWatchBehaviorData> _dataProvider = new(context.Lobby);
		private LobbyWatchBehaviorData Data => _dataProvider.Data;
		public async Task SaveData() => await _dataProvider.SaveData();

		[BotEvent(BotEventType.Initialize)]
		public void OnInitialize()
		{
			Data.RecentEventTime = DateTime.UtcNow;
			context.Lobby.TimerHandler?.FindOrCreateTimer(WatchTimerName).Start(WatchInterval);
			if (context.Lobby.MultiplayerLobby?.Players.Count == 0)
				context.Lobby.TimerHandler?.FindOrCreateTimer(DisbandCheckTimerName).Start(EmptyDisbandLeadTime);
		}

		[BotEvent(BotEventType.TimerFinished, WatchTimerName)]
		public void OnWatchTimerElapsed()
		{
			context.Lobby.TimerHandler?.FindOrCreateTimer(WatchTimerName).Start(WatchInterval);
			QueueEndedCheck();
		}

		[BotEvent(BotEventType.TimerFinished, DisbandCheckTimerName)]
		public void OnDisbandCheckTimerElapsed()
		{
			var lobby = context.Lobby;
			var room = lobby.MultiplayerLobby;
			if (room == null || room.Players.Count > 0)
				return;

			lobby.TimerHandler?.FindOrCreateTimer(DisbandCheckTimerName).Start(DisbandPollInterval);
			QueueEndedCheck();
		}

		[BotEvent(BotEventType.LobbyClosed)]
		public void OnLobbyClosed() => QueueEndedCheck();

		private void QueueEndedCheck()
		{
			// Shutdown drains this event pump, so verify and reconnect off it.
			var lobby = context.Lobby;
			var room = lobby.MultiplayerLobby;
			var timers = lobby.TimerHandler;
			var connection = lobby.BanchoConnection;
			var client = connection.BanchoClient;
			if (room == null || timers == null || !connection.IsConnected || client == null)
				return;

			if (Interlocked.Exchange(ref _checking, 1) != 0)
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
				finally
				{
					Volatile.Write(ref _checking, 0);
				}
			});
		}

		#region Events

		[BotEvent(BotEventType.PlayerJoined)]
		public void OnPlayerJoined()
		{
			Data.RecentEventTime = DateTime.UtcNow;
			var disbandTimer = context.Lobby.TimerHandler?.FindOrCreateTimer(DisbandCheckTimerName);
			if (disbandTimer?.IsActive == true)
				disbandTimer.Stop();
		}

		[BotEvent(BotEventType.PlayerDisconnected)]
		public void OnPlayerDisconnected()
		{
			Data.RecentEventTime = DateTime.UtcNow;
			if (context.Lobby.MultiplayerLobby?.Players.Count == 0)
				context.Lobby.TimerHandler?.FindOrCreateTimer(DisbandCheckTimerName).Start(EmptyDisbandLeadTime);
		}

		[BotEvent(BotEventType.MatchFinished)]
		public void OnMatchFinished() => Data.RecentEventTime = DateTime.UtcNow;

		#endregion
	}
}

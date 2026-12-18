using BanchoSharp.Interfaces;
using MackMultiBot.Interfaces;
using MackMultiBot.Logging;

namespace MackMultiBot.Data
{
	public class Vote(string name, string detailedName, ILobby lobby, double? requiredRatio = null) : IVote
	{
		public string Name => name;

		public bool IsActive { get; set; }

		public List<string> Votes { get; set; } = [];

		public int? RequiredVotesOverride { get; set; }

		static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(4);
		readonly object _lock = new();
		DateTime _cooldownUntil = DateTime.MinValue;

		public bool AddPlayerVote(IMultiplayerPlayer player)
		{
			if (lobby == null) return false;

			lock (_lock)
			{
				if (DateTime.UtcNow < _cooldownUntil) return false;

				if (!IsActive)
				{
					IsActive = true;
					Votes.Clear();
				}

				RemoveIrrelevantVotes();

				if (!Votes.Contains(player.Name))
					Votes.Add(player.Name);

				int playerCount = lobby.MultiplayerLobby!.Players.Count;
				int requiredVotes = RequiredVotesOverride ?? (requiredRatio.HasValue
					? Math.Max((int)Math.Ceiling(playerCount * requiredRatio.Value), 1)
					: Math.Max(playerCount / 2 + 1, 1));

				if (Votes.Count >= requiredVotes)
				{
					Logger.Log(LogLevel.Info, $"Vote: Passed vote {Name} successfully");

					lobby.BanchoConnection.MessageHandler.SendMessage(lobby.MultiplayerLobby!.ChannelName, $"{detailedName} vote passed! ({Votes.Count}/{requiredVotes})");

					Reset();

					return true;
				}

				lobby.BanchoConnection.MessageHandler.SendMessage(lobby.MultiplayerLobby!.ChannelName, $"{detailedName} vote ({Votes.Count}/{requiredVotes})");

				return false;
			}
		}

		public void Abort()
		{
			lock (_lock)
			{
				Logger.Log(LogLevel.Trace, $"Vote: Aborted vote {name} with {Votes.Count} vote(s)");
				Reset();
			}
		}

		void Reset()
		{
			IsActive = false;
			Votes.Clear();
			RequiredVotesOverride = null;
			_cooldownUntil = DateTime.UtcNow + Cooldown;
		}

		void RemoveIrrelevantVotes()
		{
			if (lobby.MultiplayerLobby == null) return;

			foreach (var vote in Votes.ToList().Where(vote => lobby.MultiplayerLobby.Players.All(x => x.Name != vote)))
			{
				Logger.Log(LogLevel.Trace, $"Vote: Removed player '{Name}' from vote {vote}, player disconnected");

				Votes.Remove(vote);
			}
		}
	}
}

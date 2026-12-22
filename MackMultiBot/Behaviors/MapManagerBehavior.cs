using BanchoSharp.Multiplayer;
using MackMultiBot.Behaviors.Data;
using MackMultiBot.Data;
using MackMultiBot.Database;
using MackMultiBot.Database.Entities;
using MackMultiBot.Interfaces;
using OsuSharp.Enums;
using OsuSharp.Models.Beatmaps;
using MackMultiBot.Logging;
using MackMultiBot.Database.Databases;
using MackMultiBot.Services;
using System.Linq;
using System.Text.RegularExpressions;

namespace MackMultiBot.Behaviors
{
	public class MapManagerBehavior(BehaviorEventContext context) : IBehavior, IBehaviorDataConsumer
	{
		readonly BehaviorDataProvider<MapManagerBehaviorData> _dataProvider = new(context.Lobby);
		private MapManagerBehaviorData Data => _dataProvider.Data;
		public async Task SaveData() => await _dataProvider.SaveData();

		static readonly (string Name, string UrlTemplate)[] Mirrors =
		[
			("Hinai", "https://mirror.hinamizawa.ai/api/v1/hinai/d/{0}"),
			("BeatConnect", "https://beatconnect.io/b/{0}"),
			("Sayobot", "https://dl.sayobot.cn/beatmaps/download/full/{0}"),
			("Akatsuki", "https://beatmaps.akatsuki.gg/api/d/{0}"),
			("Nekoha", "https://mirror.nekoha.moe/d/{0}"),
		];

		static string FormatMirrorLinks(int mapsetId, bool numbered) =>
			string.Join(
				numbered ? " " : " | ",
				Mirrors.Select((m, i) => $"[{string.Format(m.UrlTemplate, mapsetId)} {(numbered ? (i + 1).ToString() : m.Name)}]"));

		static string FormatLength(TimeSpan length, bool padMinutes = false)
		{
			if (length < TimeSpan.Zero)
				length = TimeSpan.Zero;
			int totalMinutes = (int)Math.Floor(length.TotalMinutes);
			return padMinutes ? $"{totalMinutes:00}:{length.Seconds:00}" : $"{totalMinutes}:{length.Seconds:00}";
		}

		#region Command Events

		[BotEvent(BotEventType.Command, "timeleft")]
		public void OnTimeLeftCommand(CommandContext commandContext)
		{
			if (commandContext.Lobby?.MultiplayerLobby == null || !commandContext.Lobby.MultiplayerLobby.MatchInProgress || commandContext.Player == null)
				return;


            TimeSpan timePassed = DateTime.UtcNow - Data.LastMatchStartTime;

			string message = $"Estimated time left of current map: {FormatLength(Data.BeatmapInfo.Length - timePassed)}";

            if (commandContext.Args.Length >= 1 && commandContext.Args[0].ToLower() == "ping")
			{
				Data.PlayersToPing.Add(commandContext.Player.Name.ToIrcNameFormat());
                message += ". You will be pinged when the match has finished.";
			}

            commandContext.Reply(message);
        }

		[BotEvent(BotEventType.Command, "rules")]
		public void OnRulesCommand(CommandContext commandContext)
		{
			var ruleConfig = commandContext.Lobby?.LobbyConfiguration.RuleConfig;

			if (ruleConfig == null || (!ruleConfig.LimitDifficulty && !ruleConfig.LimitMapLength))
			{
				commandContext.Reply("This lobby has no rule configuration set up.");
				return;
			}
			Console.WriteLine(ruleConfig.LimitDifficulty);
			Console.WriteLine(ruleConfig.LimitMapLength);

			if (ruleConfig.LimitDifficulty)
				commandContext.Reply($"Difficulty: {ruleConfig.MinimumDifficulty:0.00}* - {ruleConfig.MaximumDifficulty + ruleConfig.DifficultyMargin:0.00}*");

			if (ruleConfig.LimitMapLength)
				commandContext.Reply($"Map Length: {FormatLength(TimeSpan.FromSeconds(ruleConfig.MinimumMapLength))}" +
									$" - {FormatLength(TimeSpan.FromSeconds(ruleConfig.MaximumMapLength))}");
		}

		[BotEvent(BotEventType.Command, "mirror")]
		public void OnMirrorCommand(CommandContext commandContext)
		{
			int mapsetId = Data.BeatmapInfo.SetId;

			commandContext.Reply(FormatMirrorLinks(mapsetId, numbered: false));
		}

		[BotEvent(BotEventType.Command, "maptags")]
		public async Task OnMapTagsCommand(CommandContext commandContext)
		{
			int beatmapId = 0;
			int? beatmapSetId = null;

			if (commandContext.Args.Length > 0)
			{
				string rawArg = commandContext.Args[0].Trim();
				var idMatch = Regex.Match(rawArg, @"(\d+)$");
				if (!idMatch.Success || !int.TryParse(idMatch.Groups[1].Value, out beatmapId) || beatmapId <= 0)
				{
					commandContext.Reply("Usage: !mt [beatmap_id]");
					return;
				}
			}
			else
			{
				beatmapId = Data.BeatmapInfo.Id;
				beatmapSetId = Data.BeatmapInfo.SetId > 0 ? Data.BeatmapInfo.SetId : null;

				if (beatmapId <= 0 && context.MultiplayerLobby.CurrentBeatmap?.Id is int currentId && currentId > 0)
				{
					beatmapId = currentId;
					beatmapSetId = null;
				}
			}

			if (beatmapId <= 0)
			{
				commandContext.Reply("No beatmap is currently selected.");
				return;
			}

			try
			{
				var result = await context.Lobby.Bot.BeatmapTagService.GetBeatmapTagsAsync(beatmapId, beatmapSetId);
				if (result == null)
				{
					commandContext.Reply($"Could not fetch map tags for beatmap {beatmapId}.");
					return;
				}

				commandContext.Reply(BeatmapTagService.FormatTagsReply(result));
			}
			catch (Exception e)
			{
				Logger.Log(LogLevel.Error, $"MapManagerBehavior: Error fetching map tags for beatmap {beatmapId}: {e}");
				commandContext.Reply("Failed to fetch map tags from osu! API.");
			}
		}

		[BotEvent(BotEventType.Command, "overriderules")]
		public void OnOverrideRulesCommand(CommandContext commandContext)
		{
			Data.RuleOverrideActive = true;
			commandContext.Reply("Lobby rules overridden, any submitted beatmap can now be picked until the next host is set.");
			Logger.Log(LogLevel.Info, $"MapManagerBehavior: Rules overridden by lobby administrator {commandContext.Player?.Name}");
		}

		#endregion

		#region Bot Events

		[BotEvent(BotEventType.MapChanged)]
		public async Task OnMapChanged(BeatmapShell beatmapShell)
		{
			var initialRoom = context.Lobby.MultiplayerLobby;
			bool IsCurrentMapCallback() =>
				!context.IsExecutionCancelled
				&& initialRoom == context.Lobby.MultiplayerLobby
				&& context.MultiplayerLobby.CurrentBeatmap?.Id == beatmapShell.Id;

			// Prevents the bot from applying the same map repeatedly
			bool isBotApplied = beatmapShell.Id == Data.LastBotAppliedBeatmapId;
			if (isBotApplied)
				Data.LastBotAppliedBeatmapId = 0;

			if (beatmapShell.Id == Data.PendingResetBeatmapId && Data.PendingResetBeatmapId > 0)
			{
				Data.PendingResetBeatmapId = 0;
				Data.PendingModeResetAfterMatch = false;
				Data.CurrentRuleset = Ruleset.Osu;
				Data.LastValidBeatmapId = beatmapShell.Id;
				Data.RequiresDoubleTime = false;

				if (Data.LastOsuBeatmapInfo != null && Data.LastOsuBeatmapInfo.Id == beatmapShell.Id)
				{
					Data.BeatmapInfo = Data.LastOsuBeatmapInfo;
				}
				else
				{
					Data.BeatmapInfo = new BeatmapInformation { Id = beatmapShell.Id };
					try
					{
						var resetBeatmapInfo = await context.UsingApiClient(async (apiClient) => await apiClient.GetBeatmapAsync(beatmapShell.Id));
						if (!IsCurrentMapCallback())
							return;

						if (resetBeatmapInfo != null)
						{
							var resetBeatmapSet = (resetBeatmapInfo as Beatmap)?.Set;
							Data.BeatmapInfo = new BeatmapInformation
							{
								Id = resetBeatmapInfo.Id,
								SetId = resetBeatmapInfo.SetId,
								Name = resetBeatmapSet?.Title ?? string.Empty,
								Artist = resetBeatmapSet?.Artist ?? string.Empty,
								Length = resetBeatmapInfo.TotalLength,
								DrainLength = resetBeatmapInfo.HitLength,
								StarRating = resetBeatmapInfo.DifficultyRating
							};
						}
					}
					catch (Exception e)
					{
						Logger.Log(LogLevel.Warn, $"MapManagerBehavior: Failed to hydrate reset beatmap {beatmapShell.Id}: {e}");
					}
				}

				return;
			}

			if (isBotApplied)
				return;

			try
			{
				var beatmapInfo = await context.UsingApiClient(async (apiClient) => await apiClient.GetBeatmapAsync(beatmapShell.Id));
				if (!IsCurrentMapCallback())
					return;

				if (beatmapInfo == null)
				{
					Logger.Log(LogLevel.Info, $"MapManagerBehavior: Invalid beatmap selected with id {beatmapShell.Id}");
					context.SendMessage("Selected beatmap is not submitted, please try another one.");
					ApplyBeatmap(Data.LastValidBeatmapId);
					return;
				}

				var difficultyAttributes = await context.UsingApiClient(async (apiClient) => await apiClient.GetDifficultyAttributesAsync(beatmapShell.Id, beatmapInfo.Ruleset));
				if (!IsCurrentMapCallback())
					return;

				if (difficultyAttributes == null)
				{
					Logger.Log(LogLevel.Warn, $"MapManagerBehavior: Failed to get beatmap information for map {beatmapShell.Id}");
					context.SendMessage("Error while trying to get beatmap information, please try another one.");
					ApplyBeatmap(Data.LastValidBeatmapId);
					return;
				}

				// Map validation
				using var dbContext = new BotDatabaseContext();
				var lobbyRuleConfig = context.Lobby.LobbyConfiguration.RuleConfig;
				var beatmapValidator = new BeatmapValidator(context.Lobby, lobbyRuleConfig!);
				var validationResult = await beatmapValidator.ValidateBeatmap(beatmapInfo, difficultyAttributes, (context.MultiplayerLobby.Mods & Mods.Freemod) != 0);
				if (!IsCurrentMapCallback())
					return;

				// DT?
				if (validationResult == MapValidationResult.InvalidDifficulty && lobbyRuleConfig!.MinimumDifficulty > Math.Round(difficultyAttributes.DifficultyRating, 2))
				{
					var dtDifficultyAttributes = await context.UsingApiClient(async (apiClient) => await apiClient.GetDifficultyAttributesAsync(beatmapShell.Id, ["DT"], beatmapInfo.Ruleset));
					if (!IsCurrentMapCallback())
						return;

					// Is map valid with DT?
					if (dtDifficultyAttributes != null && await beatmapValidator.ValidateBeatmap(beatmapInfo, dtDifficultyAttributes, (context.MultiplayerLobby.Mods & Mods.Freemod) != 0) == MapValidationResult.Valid)
					{
						if (!IsCurrentMapCallback())
							return;

						// Does room have DT selected?
						context.SendMessage("!mp settings"); // Find a way to await execution of this
						await Task.Delay(2500);
						if (!IsCurrentMapCallback())
							return;

						if ((context.MultiplayerLobby.Mods & Mods.DoubleTime) != 0)
						{
							await EnforceLobbyRules(beatmapInfo, dtDifficultyAttributes, MapValidationResult.Valid, lobbyRuleConfig, (int)Mods.DoubleTime);
							return;
						}
					}
					else if (!IsCurrentMapCallback())
					{
						return;
					}
				}

				await EnforceLobbyRules(beatmapInfo, difficultyAttributes, validationResult, lobbyRuleConfig!);
			}
			catch (HttpRequestException e)
			{
				Logger.Log(LogLevel.Error, $"MapManagerBehavior: Timed out getting beatmap information for map {beatmapShell.Id}, {e}");

				if (IsCurrentMapCallback())
					context.SendMessage("osu!api timed out while trying to get beatmap information");
			}
			catch (Exception e)
			{
				Logger.Log(LogLevel.Error, $"MapManagerBehavior: Exception while trying to get beatmap information for map {beatmapShell.Id}, {e}");
				if (IsCurrentMapCallback())
					context.SendMessage("Internal error while trying to get beatmap information");
			}
		}

		[BotEvent(BotEventType.HostChanged)]
		public void OnHostChanged() => Data.RuleOverrideActive = false;

		[BotEvent(BotEventType.PlayerDisconnected)]
		public void OnPlayerDisconnected(PlayerDisconnectedSnapshot snapshot)
		{
			if (Data.CurrentRuleset == Ruleset.Osu || (!snapshot.WasHost && !snapshot.LobbyEmpty))
				return;

			if (context.MultiplayerLobby.MatchInProgress)
			{
				Data.PendingModeResetAfterMatch = true;
				return;
			}

			ResetNonStandardMode();
		}

		[BotEvent(BotEventType.MatchStarted)]
		public async void OnMatchStarted()
		{
			Data.LastMatchStartTime = DateTime.UtcNow;
            // Some guy gave me money for this okay. https://osu.ppy.sh/b/4009988
            bool isTheMagician = Data.LastValidBeatmapId == 4009988;

            if (Data.RuleOverrideActive || isTheMagician)
			{
				Data.RuleOverrideActive = false;
				return;
			}

			var lobbyRuleConfig = context.Lobby.LobbyConfiguration.RuleConfig;
			if (lobbyRuleConfig == null || !lobbyRuleConfig.LimitDifficulty || !Data.RequiresDoubleTime)
				return;

			context.SendMessage("!mp settings");

			await Task.Delay(5000);

			// Map validation
			var beatmapInfo = await context.UsingApiClient(async (apiClient) => await apiClient.GetBeatmapAsync(Data.LastValidBeatmapId));

			if (beatmapInfo == null)
			{
				Logger.Log(LogLevel.Warn, "MapManagerBehavior: Could not fetch beatmap information during map validation.");
				return;
			}

			var difficultyAttributes = (context.MultiplayerLobby.Mods & Mods.DoubleTime) != 0
				? await context.UsingApiClient(async (apiClient) => await apiClient.GetDifficultyAttributesAsync(Data.LastValidBeatmapId, ["DT"], beatmapInfo.Ruleset))
				: await context.UsingApiClient(async (apiClient) => await apiClient.GetDifficultyAttributesAsync(Data.LastValidBeatmapId, beatmapInfo.Ruleset));

			if (difficultyAttributes == null)
			{
				Logger.Log(LogLevel.Warn, "MapManagerBehavior: Could not fetch difficulty attributes during map validation.");
				return;
			}

			using var dbContext = new BotDatabaseContext();
			var beatmapValidator = new BeatmapValidator(context.Lobby, lobbyRuleConfig);
			var validationResult = await beatmapValidator.ValidateBeatmap(beatmapInfo, difficultyAttributes, (context.MultiplayerLobby.Mods & Mods.Freemod) != 0);

			if (validationResult == MapValidationResult.Valid)
				return;

			context.SendMessage("!mp abort");
			context.SendMessage("An attempt to play an invalid beatmap was detected, aborting match.");
		}

		[BotEvent(BotEventType.MatchFinished)]
		public void OnMatchFinished()
		{
			var lobbyName = context.Lobby.LobbyConfiguration.Name;

			var link = LobbyJoinLink.ForPublicLobby(context.Lobby);
			foreach (var username in Data.PlayersToPing.Distinct(StringComparer.OrdinalIgnoreCase))
			{
				if (link != null)
				{
					context.Lobby.BanchoConnection.MessageHandler.SendMessage(username, $"The match in {lobbyName} has finished. {link}");
					continue;
				}

				// Keep Bancho's existing native invitation flow for players in passworded rooms.
				if (!string.IsNullOrEmpty(context.Lobby.LobbyConfiguration.Password))
				{
					context.Lobby.BanchoConnection.MessageHandler.SendMessage(username, $"The match in {lobbyName} has finished, you will receive an invite shortly.");
					_ = context.MultiplayerLobby.InviteAsync(username);
				}
				else
				{
					context.Lobby.BanchoConnection.MessageHandler.SendMessage(username, $"The match in {lobbyName} has finished, but the public join link is unavailable.");
				}
			}

			Data.PlayersToPing.Clear();

			ReconcilePostMatchModeReset();
		}

		[BotEvent(BotEventType.MatchAborted)]
		public void OnMatchAborted() => ReconcilePostMatchModeReset();

		void ReconcilePostMatchModeReset()
		{
			if (Data.CurrentRuleset != Ruleset.Osu && (Data.PendingModeResetAfterMatch || context.MultiplayerLobby.Players.Count == 0))
			{
				Data.PendingModeResetAfterMatch = false;
				ResetNonStandardMode();
			}
		}

		#endregion

		#region Beatmap Management

		void SendBeatmapInfo(BeatmapExtended beatmapInfo, DifficultyAttributes difficultyAttributes)
		{
			var beatmapSet = (beatmapInfo as Beatmap).Set;
			var roundedSr = Math.Round(difficultyAttributes.DifficultyRating, 2);
			var mapper = string.IsNullOrWhiteSpace(beatmapSet?.CreatorName)
				? string.Empty
				: beatmapSet.UserId > 0
					? $" by [https://osu.ppy.sh/u/{beatmapSet.UserId} {beatmapSet.CreatorName}]"
					: $" by {beatmapSet.CreatorName}";

			context.SendMessage($"[https://osu.ppy.sh/b/{beatmapInfo.Id} {beatmapSet?.Artist} - {beatmapSet?.Title} [{beatmapInfo.Version}]]{mapper} | {FormatMirrorLinks(beatmapInfo.SetId, numbered: true)} | [{beatmapInfo.Status}] {roundedSr}* {FormatLength(beatmapInfo.TotalLength, padMinutes: true)} {beatmapInfo.BPM}bpm | AR {beatmapInfo.ApproachRate}  OD {beatmapInfo.OverallDifficulty}  CS {beatmapInfo.CircleSize}  HP {beatmapInfo.HealthDrain}");
        }

		/// <summary>
		/// Applies the provided beatmap id to the lobby, will also set the last bot applied beatmap id,
		/// so we don't end up in a loop of applying the same beatmap over and over.
		/// </summary>
		void ApplyBeatmap(int beatmapId)
		{
			Data.LastBotAppliedBeatmapId = beatmapId;
			context.SendMessage($"!mp map {beatmapId} 0");
		}

		void ResetNonStandardMode()
		{
			var previousRuleset = Data.CurrentRuleset;
			int fallbackBeatmapId = Data.LastOsuBeatmapId > 0
				? Data.LastOsuBeatmapId
				: MapManagerBehaviorData.DefaultOsuBeatmapId;

			context.Lobby.TimerHandler?.FindOrCreateTimer("AutoStartTimer").Stop();

			var skipVote = context.Lobby.VoteHandler?.FindOrCreateVote("skip", "Skip the host", 0.3);
			if (skipVote != null)
				skipVote.RequiredVotesOverride = null;

			Data.PendingResetBeatmapId = fallbackBeatmapId;

			Logger.Log(LogLevel.Info, $"MapManagerBehavior: Resetting lobby from {previousRuleset} to osu!standard beatmap {fallbackBeatmapId}");
			ApplyBeatmap(fallbackBeatmapId);
		}

		void SetRulesetSkipThreshold(BeatmapExtended beatmapInfo)
		{
			var skipVote = context.Lobby.VoteHandler?.FindOrCreateVote("skip", "Skip the host", 0.3);
			if (skipVote != null)
				skipVote.RequiredVotesOverride = beatmapInfo.Ruleset != Ruleset.Osu ? 1 : null;
		}

		async Task EnforceLobbyRules(BeatmapExtended beatmapInfo, DifficultyAttributes difficultyAttributes, MapValidationResult validationResult, LobbyRuleConfiguration lobbyRuleConfig, int mods = 0)
		{
			var beatmapSet = (beatmapInfo as Beatmap).Set;
            // Some guy gave me money for this okay. https://osu.ppy.sh/b/4009988
            bool isTheMagician = beatmapInfo.Id == 4009988;

            // Rule override
            if (Data.RuleOverrideActive || isTheMagician)
			{
				Logger.Log(LogLevel.Info, "MapManagerBehavior: Rule override active, skipping beatmap rule enforcement."); 
				
				Data.BeatmapInfo = new BeatmapInformation
				{
					Id = beatmapInfo.Id,
					SetId = beatmapInfo.SetId,
					Name = beatmapSet?.Title ?? string.Empty,
					Artist = beatmapSet?.Artist ?? string.Empty,
					Length = beatmapInfo.TotalLength,
					DrainLength = beatmapInfo.HitLength,
					StarRating = difficultyAttributes.DifficultyRating
				};

				Data.LastValidBeatmapId = Data.BeatmapInfo.Id;
				Data.CurrentRuleset = beatmapInfo.Ruleset;
				Data.PendingResetBeatmapId = 0;
				Data.PendingModeResetAfterMatch = false;
				Data.LastBotAppliedBeatmapId = 0;
				Data.RequiresDoubleTime = false;

				await context.Lobby.BehaviorEventProcessor!.OnBehaviorEvent("NewMap");

				SendBeatmapInfo(beatmapInfo, difficultyAttributes);
				SetRulesetSkipThreshold(beatmapInfo);

                if (!Data.RuleOverrideActive && isTheMagician)
                    context.SendMessage("This map was brought to you by [https://osu.ppy.sh/users/22680854 svtzx]");

                return;
			}

			// Standard enforcement
			Logger.Log(LogLevel.Trace, $"MapManagerBehavior: Enforcing beatmap regulations for map {beatmapInfo.Id}, status: {validationResult}");

			if (validationResult == MapValidationResult.Valid)
			{
				Data.BeatmapInfo = new BeatmapInformation
				{
					Id = beatmapInfo.Id,
					SetId = beatmapInfo.SetId,
					Name = beatmapSet?.Title ?? string.Empty,
					Artist = beatmapSet?.Artist ?? string.Empty,
					Length = beatmapInfo.TotalLength,
					DrainLength = beatmapInfo.HitLength,
					StarRating = difficultyAttributes.DifficultyRating
				};

				Data.LastValidBeatmapId = Data.BeatmapInfo.Id;
				Data.CurrentRuleset = beatmapInfo.Ruleset;
				Data.PendingResetBeatmapId = 0;
				Data.PendingModeResetAfterMatch = false;
				if (beatmapInfo.Ruleset == Ruleset.Osu && (mods & (int)Mods.DoubleTime) == 0)
				{
					Data.LastOsuBeatmapId = Data.BeatmapInfo.Id;
					Data.LastOsuBeatmapInfo = Data.BeatmapInfo;
				}
				Data.LastBotAppliedBeatmapId = 0;
				Data.RequiresDoubleTime = (mods & (int)Mods.DoubleTime) != 0;

				await context.Lobby.BehaviorEventProcessor!.OnBehaviorEvent("NewMap");

				SendBeatmapInfo(beatmapInfo, difficultyAttributes);
				SetRulesetSkipThreshold(beatmapInfo);
				return;
			}

			ApplyBeatmap(Data.LastValidBeatmapId);

			switch (validationResult)
			{
				case MapValidationResult.InvalidDifficulty:
					context.SendMessage($"Selected beatmap ({Math.Round(difficultyAttributes.DifficultyRating, 2)}*) is outside of difficulty range of the lobby: {lobbyRuleConfig!.MinimumDifficulty:0.00}* - {(lobbyRuleConfig.MaximumDifficulty + lobbyRuleConfig.DifficultyMargin):0.00}*");
					return;

				case MapValidationResult.InvalidMapLength:
					context.SendMessage($"Selected beatmap ({FormatLength(beatmapInfo.TotalLength)}) is outside length range of the lobby: " +
						$"{FormatLength(TimeSpan.FromSeconds(lobbyRuleConfig!.MinimumMapLength))}" +
						$" - {FormatLength(TimeSpan.FromSeconds(lobbyRuleConfig.MaximumMapLength))}");
					return;
			}
		}

		#endregion
	}
}

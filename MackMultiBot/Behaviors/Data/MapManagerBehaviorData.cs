using MackMultiBot.Data;
using MackMultiBot.Interfaces;
using OsuSharp.Enums;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace MackMultiBot.Behaviors.Data
{
	public class MapManagerBehaviorData : IBehaviorData
	{
		public const int DefaultOsuBeatmapId = 975342;

		public BeatmapInformation BeatmapInfo { get; set; } = new BeatmapInformation();

		public int LastValidBeatmapId { get; set; } = DefaultOsuBeatmapId;
		public int LastOsuBeatmapId { get; set; } = DefaultOsuBeatmapId;
		public BeatmapInformation? LastOsuBeatmapInfo { get; set; }
		public int PendingResetBeatmapId { get; set; }
		public bool PendingModeResetAfterMatch { get; set; }
		public Ruleset CurrentRuleset { get; set; } = Ruleset.Osu;
		public int LastBotAppliedBeatmapId { get; set; }

		public DateTime LastMatchStartTime { get; set; } = DateTime.UtcNow;

		public List<string> PlayersToPing { get; set; } = [];

		public bool RuleOverrideActive { get; set; }

		public bool RequiresDoubleTime { get; set; }
	}
}

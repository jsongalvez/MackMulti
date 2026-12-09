using MackMultiBot.Interfaces;

namespace MackMultiBot.Commands
{
	public class MapTagsCommand : ICommand
	{
		public string Command => "maptags";

		public string[]? Aliases => ["mt", "tags"];

		public int MinimumArguments => 0;

		public bool IsGlobal => false;

		public bool AdminCommand => false;

		public string Usage => "!mt [beatmap_id]";

		public Task Execute(CommandContext ctx) => Task.CompletedTask;
	}
}

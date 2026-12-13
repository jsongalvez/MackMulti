using System.Globalization;
using MackMultiBot.Interfaces;

namespace MackMultiBot.Services;

internal static class LobbyJoinLink
{
    public static string? ForPublicLobby(ILobby? lobby)
    {
        if (lobby?.MultiplayerLobby is not { Id: > 0, IsClosed: false } room ||
            !lobby.BanchoConnection.IsConnected ||
            lobby.BehaviorEventProcessor == null ||
            !string.Equals(lobby.ChannelId, room.ChannelName, StringComparison.Ordinal) ||
            !string.Equals(lobby.BanchoConnection.MessageHandler.ChannelId, room.ChannelName, StringComparison.Ordinal) ||
            !string.IsNullOrEmpty(lobby.LobbyConfiguration.Password))
            return null;

        return $"[osump://{room.Id.ToString(CultureInfo.InvariantCulture)}/ Join lobby]";
    }
}

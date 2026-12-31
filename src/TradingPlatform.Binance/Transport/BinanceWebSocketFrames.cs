using System.Net.WebSockets;
using System.Text;

namespace TradingPlatform.Binance;

/// <summary>Shared websocket connect defaults and text-frame assembly. Stream URLs stay with each worker.</summary>
internal static class BinanceWebSocketFrames
{
    public static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(20);

    public static ClientWebSocket CreateSocket()
    {
        var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = KeepAliveInterval;
        return socket;
    }

    public static async Task CloseQuietlyAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "rotate", cancellationToken);
            }
        }
        catch
        {
            // best effort
        }
    }

    /// <summary>Reads one complete text frame. Returns null when Binance closes the socket.</summary>
    public static async Task<string?> ReadTextAsync(
        ClientWebSocket socket,
        byte[] buffer,
        MemoryStream frame,
        CancellationToken cancellationToken)
    {
        while (socket.State == WebSocketState.Open)
        {
            var result = await socket.ReceiveAsync(buffer, cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            frame.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage)
            {
                continue;
            }

            var text = Encoding.UTF8.GetString(frame.GetBuffer(), 0, (int)frame.Length);
            frame.SetLength(0);
            return text;
        }

        return null;
    }
}

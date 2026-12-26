using System.Net;
using System.Net.Sockets;

namespace GameServer;

/// <summary>
/// Одна зарегистрированная сессия игрока.
/// TCP-соединение используется для важных сообщений и обнаружения отключения.
/// UDP endpoint запоминается после первого пакета HELLO от клиента.
/// </summary>
internal sealed class Player
{
    public int Id { get; init; }
    public string Name { get; init; } = "";
    public char Symbol { get; set; }
    public Direction Direction { get; set; } = Direction.Right;
    public List<Cell> Snake { get; } = [];
    public int Score { get; set; }
    public bool Connected { get; set; } = true;
    public bool Alive { get; set; } = true;
    public IPEndPoint? UdpEndPoint { get; set; }

    public TcpClient TcpClient { get; init; } = null!;
    public StreamReader Reader { get; init; } = null!;
    public StreamWriter Writer { get; init; } = null!;

    // По одному клиенту TCP одновременно могут отправлять важное сообщение разные
    // части сервера. SemaphoreSlim не даёт двум строкам перемешаться в одном потоке.
    public SemaphoreSlim WriteLock { get; } = new(1, 1);
}

internal enum Direction
{
    Up,
    Down,
    Left,
    Right
}

internal readonly record struct Cell(int X, int Y);

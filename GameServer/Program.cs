using System.Net;
using System.Net.Sockets;
using System.Text;

namespace GameServer;

/// <summary>
/// Демонстрационная схема:
/// GameClient --TCP REGISTER/PING--> GameServer
/// GameClient --UDP HELLO/MOVE-----> GameServer
/// GameServer --UDP STATE----------> все клиенты
///
/// TCP — надёжный поток для регистрации и важных событий.
/// UDP — отдельные дейтаграммы для частых команд и снимков игрового мира.
/// </summary>
internal static class Program
{
    private const int DefaultTcpPort = 5000;
    private const int DefaultUdpPort = 5001;
    private const int MaximumPlayers = 5;
    private static readonly object WorldLock = new();
    private static readonly List<Player> Players = [];
    private static bool _gameStarted;
    private static int _nextPlayerId = 1;

    private static async Task Main(string[] args)
    {
        int tcpPort = ReadPort(args, 0, DefaultTcpPort);
        int udpPort = ReadPort(args, 1, DefaultUdpPort);
        using var shutdown = new CancellationTokenSource();

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            shutdown.Cancel();
        };

        // TcpListener ждёт входящие TCP-подключения на IP-адресе компьютера.
        // Порт — номер "двери" приложения; клиенту нужны IP-адрес и TCP-порт.
        var tcpListener = new TcpListener(IPAddress.Any, tcpPort);
        // UdpClient здесь создаёт UDP-сокет и сразу привязывает его к порту.
        // В отличие от TCP, для UDP не выполняется рукопожатие и нет постоянного
        // соединения: ReceiveAsync возвращает один отдельный пакет (дейтаграмму).
        var udpServer = new UdpClient(udpPort);
        tcpListener.Start();

        Console.WriteLine("=== SNAKE GAME SERVER ===");
        Console.WriteLine($"TCP-сервер запущен на порту {tcpPort}.");
        Console.WriteLine($"UDP-сервер запущен на порту {udpPort}.");
        Console.WriteLine("Ожидание игроков... Нажмите Ctrl+C для остановки.");

        Task acceptTask = AcceptClientsAsync(tcpListener, udpPort, shutdown.Token);
        Task udpTask = ReceiveUdpAsync(udpServer, shutdown.Token);

        try
        {
            await RunGameAsync(udpServer, shutdown.Token);
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("\nОстановка сервера...");
        }
        finally
        {
            shutdown.Cancel();
            tcpListener.Stop();
            udpServer.Close();

            lock (WorldLock)
            {
                foreach (Player player in Players)
                    player.TcpClient.Dispose();
            }

            try { await Task.WhenAll(acceptTask, udpTask); }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }

            Console.WriteLine("Сервер остановлен.");
        }
    }

    private static async Task AcceptClientsAsync(
        TcpListener listener, int udpPort, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient tcpClient;
            try
            {
                tcpClient = await listener.AcceptTcpClientAsync(cancellationToken);
            }
            catch (OperationCanceledException) { break; }
            catch (SocketException) when (cancellationToken.IsCancellationRequested) { break; }

            // Каждый клиент обслуживается своей асинхронной задачей.
            // Это не ручной Thread: ожидание сетевых данных не блокирует игровой цикл.
            _ = HandleClientAsync(tcpClient, udpPort, cancellationToken);
        }
    }

    private static async Task HandleClientAsync(
        TcpClient tcpClient, int udpPort, CancellationToken cancellationToken)
    {
        Player? player = null;
        // TcpClient — объект одного принятого TCP-соединения.
        // NetworkStream переносит байты через это соединение; Reader/Writer
        // превращают байты UTF-8 в удобные текстовые строки.
        var stream = tcpClient.GetStream();
        var reader = new StreamReader(stream, new UTF8Encoding(false));
        var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };

        try
        {
            // StreamReader.ReadLineAsync ждёт строку до символа новой строки.
            // Так TCP-поток получает понятные границы сообщений.
            string? registration = await reader.ReadLineAsync(cancellationToken);
            if (registration is null)
                return;

            string[] pieces = registration.Split(';', 2);
            if (pieces.Length != 2 || pieces[0] != "REGISTER")
            {
                await writer.WriteLineAsync("ERROR;Ожидалась регистрация REGISTER;имя");
                return;
            }

            string name = CleanName(pieces[1]);
            if (name.Length == 0)
            {
                await writer.WriteLineAsync("ERROR;Имя не должно быть пустым");
                return;
            }

            lock (WorldLock)
            {
                int connectedCount = Players.Count(p => p.Connected);
                if (!_gameStarted && connectedCount < MaximumPlayers)
                {
                    int id = _nextPlayerId++;
                    char symbol = id == 1 ? 'X' : id == 2 ? 'O' : (char)('A' + id - 3);
                    player = new Player
                    {
                        Id = id,
                        Name = name,
                        Symbol = symbol,
                        TcpClient = tcpClient,
                        Reader = reader,
                        Writer = writer
                    };
                    Players.Add(player);
                }
            }

            if (player is null)
            {
                await writer.WriteLineAsync("ERROR;Сессия уже началась или достигнут лимит игроков");
                return;
            }

            await SendTcpAsync(player, $"WELCOME;{player.Id};{udpPort}", cancellationToken);
            Console.WriteLine($"Игрок {player.Name} (id={player.Id}) подключился.");

            bool waitingForOpponent;
            lock (WorldLock)
                waitingForOpponent = Players.Count(p => p.Connected) < 2;

            if (waitingForOpponent)
                await SendTcpAsync(player, "WAITING;Ожидание второго игрока", cancellationToken);

            // Клиент посылает PING по TCP раз в несколько секунд. Если приложение
            // закрылось или связь оборвалась, ReadLineAsync вернёт null/ошибку.
            while (!cancellationToken.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(cancellationToken);
                if (line is null)
                    break;

                if (line != "PING")
                    Console.WriteLine($"Игрок {player.Name}: неизвестная TCP-команда проигнорирована.");
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (SocketException) { }
        finally
        {
            if (player is not null)
            {
                lock (WorldLock)
                {
                    player.Connected = false;
                    player.Alive = false;
                    player.Snake.Clear();
                    player.UdpEndPoint = null;
                }

                Console.WriteLine($"Игрок {player.Name} отключился.");
            }

            tcpClient.Dispose();
        }
    }

    private static async Task ReceiveUdpAsync(UdpClient udp, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            UdpReceiveResult packet;
            try
            {
                packet = await udp.ReceiveAsync(cancellationToken);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) when (cancellationToken.IsCancellationRequested) { break; }

            string text;
            try { text = Encoding.UTF8.GetString(packet.Buffer); }
            catch { continue; }

            string[] parts = text.Split(';');
            if (parts.Length < 2 || !int.TryParse(parts[1], out int id))
                continue;

            lock (WorldLock)
            {
                Player? player = Players.FirstOrDefault(p => p.Id == id && p.Connected);
                if (player is null)
                    continue;

                if (parts[0] == "HELLO" && parts.Length == 2)
                {
                    // UDP не имеет отдельного "подключения". Первый HELLO сообщает
                    // серверу адрес и порт, откуда пришли дейтаграммы этого клиента.
                    player.UdpEndPoint = packet.RemoteEndPoint;
                    continue;
                }

                if (parts[0] != "MOVE" || parts.Length != 3 ||
                    player.UdpEndPoint is null ||
                    !player.UdpEndPoint.Equals(packet.RemoteEndPoint) ||
                    !player.Alive || !_gameStarted)
                    continue;

                if (!Enum.TryParse(parts[2], true, out Direction newDirection) ||
                    !Enum.IsDefined(typeof(Direction), newDirection))
                    continue; // Неизвестное направление просто игнорируется.

                if (IsOpposite(player.Direction, newDirection))
                    continue; // Запрещён разворот на 180 градусов.

                player.Direction = newDirection;
            }
        }
    }

    private static async Task RunGameAsync(UdpClient udp, CancellationToken cancellationToken)
    {
        // Небольшое окно регистрации позволяет подключиться не только двум первым,
        // но и остальным участникам (всего максимум пять).
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(300, cancellationToken);

            bool enoughPlayers;
            lock (WorldLock)
                enoughPlayers = Players.Count(p => p.Connected) >= 2;

            if (!enoughPlayers)
                continue;

            await Task.Delay(TimeSpan.FromSeconds(4), cancellationToken);

            List<Player> startPlayers;
            lock (WorldLock)
            {
                startPlayers = Players.Where(p => p.Connected).ToList();
                if (startPlayers.Count < 2)
                    continue;

                _gameStarted = true;
            }

            GameLogic logic = new();
            lock (WorldLock)
                logic.Start(startPlayers);

            Console.WriteLine("Игра началась!");
            foreach (Player player in startPlayers)
                await SendTcpAsync(player, $"START;{player.Id};{player.Symbol}", cancellationToken);

            await PlayAsync(udp, logic, cancellationToken);
            return;
        }
    }

    private static async Task PlayAsync(
        UdpClient udp, GameLogic logic, CancellationToken cancellationToken)
    {
        int tick = 0;
        bool gameOver = false;

        while (!gameOver && !cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(300, cancellationToken);

            string snapshot;
            IPEndPoint[] endpoints;
            List<Player> players;

            lock (WorldLock)
            {
                players = Players.ToList();
                logic.Update(players);
                gameOver = logic.IsGameOver(players);
                snapshot = logic.CreateSnapshot(players, ++tick, gameOver);
                endpoints = players
                    .Where(p => p.Connected && p.UdpEndPoint is not null)
                    .Select(p => p.UdpEndPoint!)
                    .ToArray();
            }

            byte[] bytes = Encoding.UTF8.GetBytes(snapshot);
            foreach (IPEndPoint endpoint in endpoints)
            {
                try
                {
                    await udp.SendAsync(bytes, bytes.Length, endpoint);
                }
                catch (SocketException) { /* Следующий снимок тоже будет отправлен. */ }
            }

            if (gameOver)
            {
                int winnerId;
                Player? winner;
                lock (WorldLock)
                {
                    winnerId = logic.GetWinnerId(Players);
                    winner = Players.FirstOrDefault(p => p.Id == winnerId);
                }

                string result = winnerId == 0 || winner is null
                    ? "GAMEOVER;TIE;Ничья по очкам"
                    : $"GAMEOVER;{winner.Id};{winner.Name};{winner.Score}";

                Console.WriteLine(winner is null
                    ? "Игра завершена. Ничья по очкам."
                    : $"Игра завершена. Победитель: {winner.Name} ({winner.Score} очков).");

                foreach (Player player in players.Where(p => p.Connected))
                    await SendTcpAsync(player, result, cancellationToken);
            }
        }
    }

    private static async Task SendTcpAsync(
        Player player, string message, CancellationToken cancellationToken)
    {
        await player.WriteLock.WaitAsync(cancellationToken);
        try
        {
            await player.Writer.WriteLineAsync(message);
            await player.Writer.FlushAsync(cancellationToken);
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            player.WriteLock.Release();
        }
    }

    private static string CleanName(string value)
    {
        // Ограничиваем символы, чтобы имя не ломало простой текстовый протокол.
        string cleaned = new(value.Trim()
            .Where(c => char.IsLetterOrDigit(c) || c == '_' || c == '-')
            .Take(12)
            .ToArray());
        return cleaned;
    }

    private static bool IsOpposite(Direction a, Direction b) =>
        (a == Direction.Up && b == Direction.Down) ||
        (a == Direction.Down && b == Direction.Up) ||
        (a == Direction.Left && b == Direction.Right) ||
        (a == Direction.Right && b == Direction.Left);

    private static int ReadPort(string[] args, int index, int fallback) =>
        args.Length > index && int.TryParse(args[index], out int port) &&
        port is > 0 and <= 65535 ? port : fallback;
}

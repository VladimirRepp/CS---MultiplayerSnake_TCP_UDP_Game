using System.Net;
using System.Net.Sockets;
using System.Text;

namespace GameClient;

/// <summary>
/// TCP устанавливает надёжное соединение для регистрации и важных уведомлений.
/// UDP используется отдельно: клиент отправляет направления, а принимает
/// периодические снимки мира. Обе операции идут асинхронно, не блокируя ввод.
/// </summary>
internal static class Program
{
    private static async Task Main()
    {
        Console.WriteLine("=== MULTIPLAYER SNAKE ===");
        Console.Write("Введите IP сервера: ");
        string hostText = (Console.ReadLine() ?? "").Trim();

        if (!IPAddress.TryParse(hostText, out IPAddress? address))
        {
            Console.WriteLine("В этой учебной версии введите IP-адрес, например 127.0.0.1.");
            return;
        }

        int tcpPort = ReadPort("Введите TCP-порт (5000): ", 5000);
        Console.Write("Введите имя игрока: ");
        string name = new((Console.ReadLine() ?? "")
            .Where(c => char.IsLetterOrDigit(c) || c == '_' || c == '-')
            .Take(12).ToArray());

        if (name.Length == 0)
        {
            Console.WriteLine("Имя не должно быть пустым.");
            return;
        }

        using var tcp = new TcpClient();
        using var cancellation = new CancellationTokenSource();
        UdpClient? udp = null;

        try
        {
            Console.WriteLine("Подключение к серверу...");
            await tcp.ConnectAsync(address, tcpPort);
            NetworkStream stream = tcp.GetStream();
            using var reader = new StreamReader(stream, new UTF8Encoding(false));
            using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
            using var tcpWriteLock = new SemaphoreSlim(1, 1);

            // StreamWriter добавляет перевод строки. На сервере StreamReader читает
            // строку целиком, поэтому TCP-поток превращается в сообщения.
            await writer.WriteLineAsync($"REGISTER;{name}");
            string? welcome = await reader.ReadLineAsync(cancellation.Token);
            if (welcome is null || welcome.StartsWith("ERROR;", StringComparison.Ordinal))
            {
                Console.WriteLine(welcome ?? "Сервер закрыл соединение.");
                return;
            }

            string[] welcomeParts = welcome.Split(';');
            if (welcomeParts.Length != 3 || welcomeParts[0] != "WELCOME" ||
                !int.TryParse(welcomeParts[1], out int playerId) ||
                !int.TryParse(welcomeParts[2], out int udpPort))
            {
                Console.WriteLine($"Неожиданный ответ сервера: {welcome}");
                return;
            }

            Console.WriteLine($"Подключение успешно! Ваш id: {playerId}");
            // Клиентский UdpClient привязывается к свободному локальному порту.
            // UDP не подтверждает получение или порядок пакетов и может потерять,
            // повторить либо переставить дейтаграммы — следующий STATE обновит экран.
            udp = new UdpClient(0);
            var serverUdp = new IPEndPoint(address, udpPort);

            // UDP-дейтаграмма — отдельный пакет. Здесь HELLO нужен, чтобы сервер
            // узнал внешний адрес и порт клиента для последующей рассылки состояния.
            await SendUdpAsync(udp, $"HELLO;{playerId}", serverUdp);

            GameState? latestState = null;
            string notice = "Ожидание второго игрока...";
            bool gameOver = false;

            Task tcpReaderTask = ReadTcpMessagesAsync(
                reader, message =>
                {
                    if (message.StartsWith("START;", StringComparison.Ordinal))
                        notice = "Игра началась!";
                    else if (message.StartsWith("WAITING;", StringComparison.Ordinal))
                        notice = "Ожидание второго игрока...";
                    else if (message.StartsWith("GAMEOVER;", StringComparison.Ordinal))
                    {
                        notice = FormatGameOver(message);
                        gameOver = true;
                    }
                    else if (message.StartsWith("ERROR;", StringComparison.Ordinal))
                    {
                        notice = message[6..];
                        if (notice.Contains("закрыл TCP-соединение", StringComparison.OrdinalIgnoreCase))
                            gameOver = true;
                    }
                }, cancellation.Token);

            Task udpReaderTask = ReceiveStatesAsync(
                udp, state => latestState = state, cancellation.Token);

            Task pingTask = SendPingsAsync(writer, tcpWriteLock, cancellation.Token);

            Console.WriteLine("Управление: W — вверх, A — влево, S — вниз, D — вправо. Esc — выход.");
            int lastDrawnTick = -1;
            string lastDrawnNotice = "";

            while (!gameOver && !cancellation.IsCancellationRequested)
            {
                if (latestState is not null &&
                    (latestState.Tick != lastDrawnTick || notice != lastDrawnNotice))
                {
                    GameRenderer.Draw(latestState, playerId, notice);
                    lastDrawnTick = latestState.Tick;
                    lastDrawnNotice = notice;
                }

                // Console.KeyAvailable позволяет одновременно обновлять экран и
                // принимать клавиши без блокирующего Console.ReadKey().
                if (Console.KeyAvailable)
                {
                    ConsoleKey key = Console.ReadKey(intercept: true).Key;
                    if (key == ConsoleKey.Escape)
                        break;

                    string? direction = key switch
                    {
                        ConsoleKey.W or ConsoleKey.UpArrow => "UP",
                        ConsoleKey.S or ConsoleKey.DownArrow => "DOWN",
                        ConsoleKey.A or ConsoleKey.LeftArrow => "LEFT",
                        ConsoleKey.D or ConsoleKey.RightArrow => "RIGHT",
                        _ => null
                    };

                    if (direction is not null)
                        await SendUdpAsync(udp, $"MOVE;{playerId};{direction}", serverUdp);
                }

                await Task.Delay(50, cancellation.Token);
            }

            cancellation.Cancel();
            udp.Close();
            try { await Task.WhenAll(tcpReaderTask, udpReaderTask, pingTask); }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }

            Console.WriteLine($"\n{notice}");
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("Соединение завершено.");
        }
        catch (SocketException ex)
        {
            Console.WriteLine($"Не удалось подключиться: {ex.Message}");
        }
        catch (IOException ex)
        {
            Console.WriteLine($"Сетевая ошибка: {ex.Message}");
        }
        finally
        {
            cancellation.Cancel();
            udp?.Close();
        }
    }

    private static async Task ReceiveStatesAsync(
        UdpClient udp, Action<GameState> onState, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            UdpReceiveResult result = await udp.ReceiveAsync(cancellationToken);
            GameState? state = GameRenderer.Parse(Encoding.UTF8.GetString(result.Buffer));
            if (state is not null)
                onState(state);
        }
    }

    private static async Task ReadTcpMessagesAsync(
        StreamReader reader, Action<string> onMessage, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            string? line = await reader.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                onMessage("ERROR;Сервер закрыл TCP-соединение");
                return;
            }

            onMessage(line);
        }
    }

    private static async Task SendPingsAsync(
        StreamWriter writer, SemaphoreSlim writeLock, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            await writeLock.WaitAsync(cancellationToken);
            try
            {
                await writer.WriteLineAsync("PING");
                await writer.FlushAsync(cancellationToken);
            }
            finally
            {
                writeLock.Release();
            }
        }
    }

    private static async Task SendUdpAsync(UdpClient udp, string message, IPEndPoint endpoint)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(message);
        await udp.SendAsync(bytes, bytes.Length, endpoint);
    }

    private static string FormatGameOver(string message)
    {
        string[] parts = message.Split(';');
        if (parts.Length >= 2 && parts[1] == "TIE")
            return "Игра завершена: ничья по очкам.";
        if (parts.Length >= 4)
            return $"Победитель: {parts[2]} — {parts[3]} очков.";
        return "Игра завершена.";
    }

    private static int ReadPort(string prompt, int fallback)
    {
        Console.Write(prompt);
        return int.TryParse(Console.ReadLine(), out int port) && port is > 0 and <= 65535
            ? port
            : fallback;
    }
}

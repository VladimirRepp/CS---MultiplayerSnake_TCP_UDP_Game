namespace GameClient;

internal sealed record PlayerView(
    int Id, string Name, int Score, bool Alive, string Direction, char Symbol, List<(int X, int Y)> Snake);

internal sealed record GameState(
    int Tick, bool Running, int FoodX, int FoodY, int WinnerId, List<PlayerView> Players);

/// <summary>
/// Принимает UDP-снимок мира и рисует его. Клиент не двигает змей и не проверяет
/// столкновения: он только показывает серверное состояние.
/// </summary>
internal static class GameRenderer
{
    public static GameState? Parse(string packet)
    {
        try
        {
            string[] sections = packet.Split(';');
            if (sections.Length < 6 || sections[0] != "STATE")
                return null;

            var views = new List<PlayerView>();
            foreach (string record in sections.Skip(6))
            {
                string[] fields = record.Split(',', 7);
                if (fields.Length != 7 ||
                    !int.TryParse(fields[0], out int id) ||
                    !int.TryParse(fields[2], out int score))
                    continue;

                var body = new List<(int X, int Y)>();
                if (!string.IsNullOrEmpty(fields[6]))
                {
                    foreach (string point in fields[6].Split('|'))
                    {
                        string[] xy = point.Split(':');
                        if (xy.Length == 2 &&
                            int.TryParse(xy[0], out int x) &&
                            int.TryParse(xy[1], out int y))
                            body.Add((x, y));
                    }
                }

                views.Add(new PlayerView(
                    id, fields[1], score, fields[3] == "1", fields[4],
                    fields[5].Length > 0 ? fields[5][0] : '?', body));
            }

            return new GameState(
                int.Parse(sections[1]),
                sections[2] == "1",
                int.Parse(sections[3]),
                int.Parse(sections[4]),
                int.Parse(sections[5]),
                views);
        }
        catch
        {
            // UDP-пакет может быть потерян или повреждён. Некорректный снимок
            // пропускаем: скоро сервер пришлёт следующий.
            return null;
        }
    }

    public static void Draw(GameState state, int ownId, string notice)
    {
        Console.Clear();
        Console.WriteLine("=== MULTIPLAYER SNAKE ===");
        Console.WriteLine("Управление: W/A/S/D, выход: Esc");
        Console.WriteLine($"Шаг мира: {state.Tick}    {notice}");
        Console.WriteLine();

        char[,] board = new char[GameServerWidth, GameServerHeight];
        for (int y = 0; y < GameServerHeight; y++)
        for (int x = 0; x < GameServerWidth; x++)
            board[x, y] = ' ';

        foreach (PlayerView player in state.Players.Where(p => p.Alive))
        {
            foreach ((int x, int y) in player.Snake)
            {
                if (x >= 0 && x < GameServerWidth && y >= 0 && y < GameServerHeight)
                    board[x, y] = player.Symbol;
            }
        }

        if (state.FoodX >= 0 && state.FoodY >= 0 &&
            state.FoodX < GameServerWidth && state.FoodY < GameServerHeight)
            board[state.FoodX, state.FoodY] = '@';

        Console.WriteLine(new string('#', GameServerWidth + 2));
        for (int y = 0; y < GameServerHeight; y++)
        {
            Console.Write('#');
            for (int x = 0; x < GameServerWidth; x++)
                Console.Write(board[x, y]);
            Console.WriteLine('#');
        }
        Console.WriteLine(new string('#', GameServerWidth + 2));
        Console.WriteLine();

        foreach (PlayerView player in state.Players)
        {
            string status = player.Alive ? "в игре" : "выбыл";
            string you = player.Id == ownId ? " (вы)" : "";
            Console.WriteLine($"{player.Symbol} {player.Name}{you}: {player.Score} очков — {status}");
        }

        if (!state.Running)
            Console.WriteLine("\nРаунд завершён.");
    }

    private const int GameServerWidth = 30;
    private const int GameServerHeight = 15;
}

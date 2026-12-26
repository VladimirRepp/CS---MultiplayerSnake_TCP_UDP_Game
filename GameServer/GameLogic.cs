namespace GameServer;

/// <summary>
/// Простые правила мира: размещение змеек, один шаг движения, столкновения,
/// еда и очки. Этот класс не знает о сокетах — он меняет только серверную модель.
/// </summary>
internal sealed class GameLogic
{
    public const int Width = 30;
    public const int Height = 15;

    private readonly Random _random = new();
    public Cell Food { get; private set; }

    public void Start(List<Player> players)
    {
        // Спавним змейки в заранее выбранных безопасных местах. У каждой три клетки.
        // Положение хранится от головы к хвосту.
        Cell[] heads =
        [
            new(4, 3), new(25, 11), new(25, 3), new(4, 11), new(15, 7)
        ];
        Direction[] directions =
        [
            Direction.Right, Direction.Left, Direction.Down, Direction.Up, Direction.Right
        ];

        for (int i = 0; i < players.Count; i++)
        {
            Player player = players[i];
            player.Symbol = GetSymbol(i);
            player.Direction = directions[i];
            player.Snake.Clear();
            player.Alive = player.Connected;

            if (!player.Alive)
                continue;

            Cell head = heads[i];
            Cell behind = Step(head, Opposite(player.Direction));
            Cell tail = Step(behind, Opposite(player.Direction));

            player.Snake.Add(head);
            player.Snake.Add(behind);
            player.Snake.Add(tail);
        }

        PlaceFood(players);
    }

    public void Update(List<Player> players)
    {
        Player[] alive = players.Where(p => p.Connected && p.Alive).ToArray();
        if (alive.Length == 0)
            return;

        var nextHeads = new Dictionary<int, Cell>();
        var willEat = new Dictionary<int, bool>();

        foreach (Player player in alive)
        {
            Cell next = Step(player.Snake[0], player.Direction);
            nextHeads[player.Id] = next;
            willEat[player.Id] = next == Food;
        }

        var crashed = new HashSet<int>();

        // Проверяем стены, собственное тело и тела соперников.
        foreach (Player player in alive)
        {
            Cell next = nextHeads[player.Id];

            if (next.X < 0 || next.X >= Width || next.Y < 0 || next.Y >= Height)
            {
                crashed.Add(player.Id);
                continue;
            }

            foreach (Player bodyOwner in alive)
            {
                // Проверяем все старые клетки, включая голову соперника:
                // после шага старая голова становится частью его тела.
                for (int i = 0; i < bodyOwner.Snake.Count; i++)
                {
                    // Если змейка не ест, её хвост уходит на этом шаге и клетка
                    // хвоста становится свободной. Если ест — хвост остаётся.
                    bool isVacatingTail =
                        i == bodyOwner.Snake.Count - 1 && !willEat[bodyOwner.Id];

                    if (!isVacatingTail && next == bodyOwner.Snake[i])
                    {
                        crashed.Add(player.Id);
                        break;
                    }
                }
            }
        }

        // Одновременное столкновение головами: если головы пришли в одну клетку
        // или поменялись местами за один шаг, выбывают оба игрока.
        for (int i = 0; i < alive.Length; i++)
        {
            for (int j = i + 1; j < alive.Length; j++)
            {
                Player a = alive[i];
                Player b = alive[j];
                Cell nextA = nextHeads[a.Id];
                Cell nextB = nextHeads[b.Id];

                if (nextA == nextB ||
                    (nextA == b.Snake[0] && nextB == a.Snake[0]))
                {
                    crashed.Add(a.Id);
                    crashed.Add(b.Id);
                }
            }
        }

        foreach (Player player in alive)
        {
            if (crashed.Contains(player.Id))
            {
                player.Alive = false;
                player.Snake.Clear();
                continue;
            }

            bool ate = willEat[player.Id];
            player.Snake.Insert(0, nextHeads[player.Id]);

            if (ate)
            {
                player.Score += 10;
            }
            else
            {
                player.Snake.RemoveAt(player.Snake.Count - 1);
            }
        }

        if (alive.Any(p => !crashed.Contains(p.Id) && willEat[p.Id]))
            PlaceFood(players);
    }

    public bool IsGameOver(List<Player> players) =>
        !players.Any(p => p.Connected && p.Alive);

    public string CreateSnapshot(List<Player> players, int tick, bool gameOver)
    {
        // Строковый формат намеренно простой для учебного проекта:
        // STATE;tick;running;foodX;foodY;winnerId;id,name,score,alive,dir,symbol,x:y|...
        // Имена очищаются при регистрации, поэтому разделители не ломают разбор.
        int winnerId = GetWinnerId(players);
        var parts = new List<string>
        {
            "STATE", tick.ToString(), gameOver ? "0" : "1",
            Food.X.ToString(), Food.Y.ToString(), winnerId.ToString()
        };

        foreach (Player player in players)
        {
            string body = string.Join("|", player.Snake.Select(c => $"{c.X}:{c.Y}"));
            string record = string.Join(",",
                player.Id,
                player.Name,
                player.Score,
                player.Connected && player.Alive ? "1" : "0",
                player.Direction.ToString().ToUpperInvariant(),
                player.Symbol,
                body);
            parts.Add(record);
        }

        return string.Join(";", parts);
    }

    public int GetWinnerId(List<Player> players)
    {
        if (players.Count == 0)
            return 0;

        int highScore = players.Max(p => p.Score);
        Player[] leaders = players.Where(p => p.Score == highScore).ToArray();
        return leaders.Length == 1 ? leaders[0].Id : 0; // 0 означает ничью по очкам.
    }

    private void PlaceFood(List<Player> players)
    {
        var occupied = players
            .Where(p => p.Connected && p.Alive)
            .SelectMany(p => p.Snake)
            .ToHashSet();

        var free = new List<Cell>();
        for (int y = 0; y < Height; y++)
        for (int x = 0; x < Width; x++)
        {
            var cell = new Cell(x, y);
            if (!occupied.Contains(cell))
                free.Add(cell);
        }

        Food = free.Count == 0 ? new Cell(-1, -1) : free[_random.Next(free.Count)];
    }

    private static Cell Step(Cell cell, Direction direction) => direction switch
    {
        Direction.Up => new Cell(cell.X, cell.Y - 1),
        Direction.Down => new Cell(cell.X, cell.Y + 1),
        Direction.Left => new Cell(cell.X - 1, cell.Y),
        _ => new Cell(cell.X + 1, cell.Y)
    };

    private static Direction Opposite(Direction direction) => direction switch
    {
        Direction.Up => Direction.Down,
        Direction.Down => Direction.Up,
        Direction.Left => Direction.Right,
        _ => Direction.Left
    };

    private static char GetSymbol(int index) => index switch
    {
        0 => 'X',
        1 => 'O',
        2 => 'A',
        3 => 'B',
        _ => 'C'
    };
}

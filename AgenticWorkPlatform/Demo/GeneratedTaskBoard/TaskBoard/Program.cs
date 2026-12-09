using TaskBoardApp;

var board = new TaskBoard();
Console.WriteLine("TaskBoard: add <title> | list | done <id> | exit");

while (true)
{
    Console.Write("> ");
    var input = Console.ReadLine();
    if (input is null)
    {
        break;
    }

    var parts = input.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length == 0)
    {
        continue;
    }

    switch (parts[0].ToLowerInvariant())
    {
        case "add":
            if (parts.Length < 2)
            {
                Console.WriteLine("Usage: add <title>");
                break;
            }
            var added = board.Add(parts[1]);
            Console.WriteLine($"Added #{added.Id}: {added.Title}");
            break;
        case "list":
            foreach (var task in board.List())
            {
                Console.WriteLine($"[{(task.IsComplete ? "x" : " ")}] {task.Id}: {task.Title}");
            }
            break;
        case "done":
            if (parts.Length < 2 || !int.TryParse(parts[1], out var id) || !board.Complete(id))
            {
                Console.WriteLine("Usage: done <existing-id>");
                break;
            }
            Console.WriteLine($"Completed #{id}.");
            break;
        case "exit":
            return;
        default:
            Console.WriteLine("Unknown command.");
            break;
    }
}
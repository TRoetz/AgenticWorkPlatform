using TaskBoardApp;

var board = new TaskBoard();
var first = board.Add("Try the demo");
if (first.Id != 1 || board.List().Count != 1 || first.IsComplete)
{
    throw new InvalidOperationException("Adding and listing a task failed.");
}

if (!board.Complete(first.Id) || !board.List().Single().IsComplete)
{
    throw new InvalidOperationException("Completing a task failed.");
}

if (board.Complete(999))
{
    throw new InvalidOperationException("Completing an unknown task should fail.");
}

Console.WriteLine("All TaskBoard checks passed.");
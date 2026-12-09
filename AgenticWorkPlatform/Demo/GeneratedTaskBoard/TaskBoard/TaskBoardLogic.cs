namespace TaskBoardApp;

public sealed record TaskItem(int Id, string Title, bool IsComplete);

public sealed class TaskBoard
{
    private readonly List<TaskItem> _tasks = [];

    public TaskItem Add(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ArgumentException("Task title is required.", nameof(title));
        }

        var task = new TaskItem(_tasks.Count + 1, title.Trim(), false);
        _tasks.Add(task);
        return task;
    }

    public IReadOnlyList<TaskItem> List() => _tasks.AsReadOnly();

    public bool Complete(int id)
    {
        var index = _tasks.FindIndex(task => task.Id == id);
        if (index < 0)
        {
            return false;
        }

        _tasks[index] = _tasks[index] with { IsComplete = true };
        return true;
    }
}
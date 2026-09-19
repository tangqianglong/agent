namespace TodoSample.Core;

public sealed class TodoService
{
    private readonly object _syncRoot = new();
    private readonly List<TodoItem> _items = new();

    public TodoItem Add(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ArgumentException("Title cannot be null, empty, or whitespace.", nameof(title));
        }

        var item = new TodoItem(
            Guid.NewGuid(),
            title,
            false,
            DateTimeOffset.UtcNow);

        lock (_syncRoot)
        {
            _items.Add(item);
        }

        return item;
    }

    public IReadOnlyList<TodoItem> GetAll()
    {
        lock (_syncRoot)
        {
            return _items.ToArray();
        }
    }

    public IReadOnlyList<TodoItem> SearchByTitle(string? keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword))
        {
            return Array.Empty<TodoItem>();
        }

        lock (_syncRoot)
        {
            return _items
                .Where(item => item.Title?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true)
                .ToArray();
        }
    }

    public IReadOnlyList<TodoItem> GetByCompletionStatus(bool isCompleted)
    {
        lock (_syncRoot)
        {
            return _items
                .Where(item => item.IsCompleted == isCompleted)
                .Select(item => item with { })
                .ToArray();
        }
    }

    public bool Complete(Guid id)
    {
        lock (_syncRoot)
        {
            for (var index = 0; index < _items.Count; index++)
            {
                if (_items[index].Id != id)
                {
                    continue;
                }

                _items[index] = _items[index] with { IsCompleted = true };
                return true;
            }
        }

        return false;
    }

    public bool Delete(Guid id)
    {
        lock (_syncRoot)
        {
            for (var index = 0; index < _items.Count; index++)
            {
                if (_items[index].Id != id)
                {
                    continue;
                }

                _items.RemoveAt(index);
                return true;
            }
        }

        return false;
    }

}

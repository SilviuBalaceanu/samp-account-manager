using SampAccountManager.Models;

namespace SampAccountManager.Services;

/// <summary>Notite libere, salvate atomic in data/notes.json.</summary>
public sealed class NotesService
{
    private readonly AppPaths _paths;
    private readonly object _gate = new();
    private NotesData _data;

    public NotesService(AppPaths paths)
    {
        _paths = paths;
        _data = JsonFileStore.Load(paths.NotesFile, () => new NotesData());
        if (_data.Items == null) _data.Items = new List<Note>();
    }

    public event Action? Changed;

    /// <summary>Reincarca notitele de pe disk (de exemplu dupa restaurarea unui backup).</summary>
    public void Reload()
    {
        lock (_gate)
        {
            _data = JsonFileStore.Load(_paths.NotesFile, () => new NotesData());
            if (_data.Items == null) _data.Items = new List<Note>();
        }
        Changed?.Invoke();
    }

    public IReadOnlyList<Note> Items
    {
        get { lock (_gate) return _data.Items.OrderByDescending(n => n.Pinned).ThenByDescending(n => n.UpdatedAtUtc).ToList(); }
    }

    public Note Add(string title, string text)
    {
        var note = new Note
        {
            Title = string.IsNullOrWhiteSpace(title) ? "Notita noua" : title.Trim(),
            Text = text ?? "",
        };
        lock (_gate) _data.Items.Add(note);
        Save();
        Changed?.Invoke();
        return note;
    }

    public void Update(Guid id, string title, string text, bool pinned)
    {
        lock (_gate)
        {
            var note = _data.Items.FirstOrDefault(n => n.Id == id);
            if (note == null) return;
            note.Title = string.IsNullOrWhiteSpace(title) ? "Notita noua" : title.Trim();
            note.Text = text ?? "";
            note.Pinned = pinned;
            note.UpdatedAtUtc = DateTime.UtcNow;
        }
        Save();
    }

    public void Remove(Guid id)
    {
        lock (_gate) _data.Items.RemoveAll(n => n.Id == id);
        Save();
        Changed?.Invoke();
    }

    public void TogglePin(Guid id)
    {
        lock (_gate)
        {
            var note = _data.Items.FirstOrDefault(n => n.Id == id);
            if (note == null) return;
            note.Pinned = !note.Pinned;
            note.UpdatedAtUtc = DateTime.UtcNow;
        }
        Save();
        Changed?.Invoke();
    }

    /// <summary>Scrierea efectiva. Nu declanseaza Changed: editarea din UI nu trebuie
    /// sa recreeze lista si sa ia focusul din TextBox.</summary>
    public void Save()
    {
        try { JsonFileStore.Save(_paths.NotesFile, _data); } catch { }
    }
}

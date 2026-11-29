namespace SampAccountManager.Models;

/// <summary>O notita libera a utilizatorului, afisata in pagina Notes.</summary>
public sealed class Note
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = "";
    public string Text { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public bool Pinned { get; set; }
}

public sealed class NotesData
{
    public List<Note> Items { get; set; } = new();
}

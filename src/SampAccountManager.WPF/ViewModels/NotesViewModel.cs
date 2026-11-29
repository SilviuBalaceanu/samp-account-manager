using System.Collections.ObjectModel;
using System.Windows.Input;
using SampAccountManager.Models;
using SampAccountManager.Services;
using SampAccountManager.WPF.Infrastructure;

namespace SampAccountManager.WPF.ViewModels;

public sealed class NoteRow : ObservableObject
{
    private readonly NotesService _notes;
    public Note Note { get; }

    public NoteRow(NotesService notes, Note note) { _notes = notes; Note = note; }

    private void Commit()
    {
        Note.UpdatedAtUtc = DateTime.UtcNow;
        _notes.Save();
        OnPropertyChanged(nameof(UpdatedText));
    }

    public string Title
    {
        get => Note.Title;
        set { if (Note.Title == value) return; Note.Title = value; Commit(); OnPropertyChanged(); }
    }
    public string Text
    {
        get => Note.Text;
        set { if (Note.Text == value) return; Note.Text = value; Commit(); OnPropertyChanged(); }
    }
    public bool Pinned
    {
        get => Note.Pinned;
        set { if (Note.Pinned == value) return; Note.Pinned = value; Commit(); OnPropertyChanged(); }
    }
    public string UpdatedText => "Actualizata: " + Note.UpdatedAtUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm");
}

public sealed class NotesViewModel : ObservableObject
{
    private readonly AppServices _s;
    private NoteRow? _selected;

    public ObservableCollection<NoteRow> Rows { get; } = new();

    public NotesViewModel(AppServices s)
    {
        _s = s;
        AddCommand = new RelayCommand(Add);
        DeleteCommand = new RelayCommand(p => Delete(p as NoteRow));
        PinCommand = new RelayCommand(p => Pin(p as NoteRow));
        _s.Notes.Changed += () => UiThread.Post(Reload);
        Reload();
    }

    public ICommand AddCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand PinCommand { get; }

    public NoteRow? Selected
    {
        get => _selected;
        set => Set(ref _selected, value);
    }

    public string StatusText => $"{Rows.Count} notite · se salveaza automat in data/notes.json";

    public void Reload()
    {
        var keep = Selected?.Note.Id;
        Rows.Clear();
        foreach (var n in _s.Notes.Items) Rows.Add(new NoteRow(_s.Notes, n));
        Selected = keep is { } id ? Rows.FirstOrDefault(r => r.Note.Id == id) : Rows.FirstOrDefault();
        OnPropertyChanged(nameof(StatusText));
    }

    private void Add()
    {
        var note = _s.Notes.Add("Notita noua", "");
        Reload();
        Selected = Rows.FirstOrDefault(r => r.Note.Id == note.Id);
        _s.AddActivity("Notita adaugata");
    }

    private void Delete(NoteRow? row)
    {
        if (row == null) return;
        if (System.Windows.MessageBox.Show($"Stergi notita '{row.Title}'?", "Notite",
                System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question) != System.Windows.MessageBoxResult.Yes) return;
        _s.Notes.Remove(row.Note.Id);
    }

    private void Pin(NoteRow? row)
    {
        if (row == null) return;
        _s.Notes.TogglePin(row.Note.Id);
    }
}

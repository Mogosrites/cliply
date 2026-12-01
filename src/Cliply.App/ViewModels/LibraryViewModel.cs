using System.Collections.ObjectModel;
using Cliply.App.Infrastructure;
using Cliply.Core.Clips;

namespace Cliply.App.ViewModels;

public sealed class LibraryViewModel : ObservableObject
{
    private readonly Dictionary<string, ClipItem> _items = new(StringComparer.OrdinalIgnoreCase);
    private string _search = "";
    private int _gameIndex;
    private int _sortIndex;
    private List<string> _games = [];

    public ObservableCollection<ClipItem> Items { get; } = [];

    public List<string> SortOptions { get; } =
    [
        Strings.Get("Lib.SortNewest"), Strings.Get("Lib.SortOldest"), Strings.Get("Lib.SortLargest"),
        Strings.Get("Lib.SortLongest"), Strings.Get("Lib.SortName"),
    ];

    public List<string> Games { get => _games; private set => Set(ref _games, value); }

    public string SearchText
    {
        get => _search;
        set { if (Set(ref _search, value ?? "")) ApplyFilter(); }
    }

    public int GameIndex
    {
        get => _gameIndex;
        set { if (value >= 0 && Set(ref _gameIndex, value)) ApplyFilter(); }
    }

    public int SortIndex
    {
        get => _sortIndex;
        set { if (value >= 0 && Set(ref _sortIndex, value)) ApplyFilter(); }
    }

    public bool IsEmpty => _items.Count == 0;
    public bool HasNoResults => _items.Count > 0 && Items.Count == 0;
    public string SummaryText => Strings.Format("Lib.Summary", Fmt.Count(_items.Count), Fmt.Bytes(_items.Values.Sum(i => i.Entry.SizeBytes)));
    public string EmptyHint => Strings.Format("Lib.EmptyHint", AppHost.SaveHotkeyText);

    public void Refresh()
    {
        var clips = AppHost.Library.Clips;
        var live = new HashSet<string>(clips.Select(c => c.Path), StringComparer.OrdinalIgnoreCase);
        foreach (var gone in _items.Keys.Where(k => !live.Contains(k)).ToList()) _items.Remove(gone);
        foreach (var c in clips)
        {
            if (_items.TryGetValue(c.Path, out var item)) { if (item.Entry != c) item.Update(c); }
            else _items[c.Path] = new ClipItem(c);
        }

        string? selectedGame = _gameIndex > 0 && _gameIndex < _games.Count ? _games[_gameIndex] : null;
        var games = new List<string> { Strings.Get("Lib.AllGames") };
        games.AddRange(clips.Select(c => c.Game).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(g => g, StringComparer.CurrentCultureIgnoreCase));
        if (!games.SequenceEqual(_games))
        {
            Games = games;
            _gameIndex = selectedGame != null ? Math.Max(0, games.IndexOf(selectedGame)) : 0;
            Raise(nameof(GameIndex));
        }
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        IEnumerable<ClipItem> q = _items.Values;
        if (_gameIndex > 0 && _gameIndex < _games.Count)
        {
            string game = _games[_gameIndex];
            q = q.Where(i => i.Game.Equals(game, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrWhiteSpace(_search))
        {
            var terms = _search.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            q = q.Where(i => terms.All(t => i.Title.Contains(t, StringComparison.CurrentCultureIgnoreCase) ||
                                            i.Game.Contains(t, StringComparison.CurrentCultureIgnoreCase) ||
                                            i.DateText.Contains(t, StringComparison.CurrentCultureIgnoreCase)));
        }
        q = _sortIndex switch
        {
            1 => q.OrderBy(i => i.Entry.Created),
            2 => q.OrderByDescending(i => i.Entry.SizeBytes),
            3 => q.OrderByDescending(i => i.Entry.DurationSeconds),
            4 => q.OrderBy(i => i.Title, StringComparer.CurrentCultureIgnoreCase),
            _ => q.OrderByDescending(i => i.Entry.Created),
        };
        var list = q.ToList();
        if (!list.SequenceEqual(Items))
        {
            Items.Clear();
            foreach (var i in list) Items.Add(i);
        }
        Raise(nameof(IsEmpty)); Raise(nameof(HasNoResults)); Raise(nameof(SummaryText));
    }
}

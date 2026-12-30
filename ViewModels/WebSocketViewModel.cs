using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Loggepector.Models;
using Loggepector.Services;

namespace Loggepector.ViewModels;

public partial class WebSocketViewModel : ViewModelBase
{
    private readonly IWebSocketCaptureService _service;
    private readonly List<WebSocketLog> _all = new();
    private readonly HashSet<long> _ids = new();
    private readonly DispatcherTimer _filterTimer;
    private bool _closed;
    private readonly DispatcherTimer _findTimer;
    private WebSocketLog[] _findMatches = Array.Empty<WebSocketLog>();
    private int _findIndex = -1;
    private int _copyNoticeVersion;
    public ObservableCollection<SearchBadgeViewModel> SearchBadges { get; } = new();
    public bool HasSearchBadges => SearchBadges.Count > 0;
    [ObservableProperty] private bool _isFindVisible;
    [ObservableProperty] private string _findText = string.Empty;
    [ObservableProperty] private WebSocketLog? _currentFindMessage;
    [ObservableProperty] private string _copyNotice = string.Empty;
    public string ActiveFindText => IsFindVisible ? FindText : string.Empty;
    public string FindCountLabel => $"{(_findIndex < 0 ? 0 : _findIndex + 1)} / {_findMatches.Length}";

    partial void OnFindTextChanged(string value)
    {
        OnPropertyChanged(nameof(ActiveFindText));
        _findTimer.Stop();
        _findTimer.Start();
    }
    partial void OnIsFindVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(ActiveFindText));
        RefreshFindMatches();
    }

    private void RefreshFindMatches()
    {
        var previous = CurrentFindMessage;
        _findMatches = IsFindVisible && !string.IsNullOrWhiteSpace(FindText)
            ? Messages.Where(entry => entry.Text.Contains(FindText, StringComparison.OrdinalIgnoreCase)).ToArray()
            : Array.Empty<WebSocketLog>();
        _findIndex = previous is null ? -1 : Array.IndexOf(_findMatches, previous);
        if (_findIndex < 0 && _findMatches.Length > 0) _findIndex = 0;
        CurrentFindMessage = _findIndex < 0 ? null : _findMatches[_findIndex];
        OnPropertyChanged(nameof(FindCountLabel));
    }

    [RelayCommand]
    private void FindNext() => MoveFind(1);
    [RelayCommand]
    private void FindPrevious() => MoveFind(-1);
    [RelayCommand]
    private void CloseFind() => IsFindVisible = false;
    private void MoveFind(int direction)
    {
        _findTimer.Stop();
        RefreshFindMatches();
        if (_findMatches.Length == 0) return;
        _findIndex = (_findIndex + direction + _findMatches.Length) % _findMatches.Length;
        CurrentFindMessage = _findMatches[_findIndex];
        OnPropertyChanged(nameof(FindCountLabel));
    }

    [RelayCommand]
    private void SearchBadge(BadgeSearchRequest request)
    {
        if (!request.Add) { SearchBadges.Clear(); Query = string.Empty; }
        if (!SearchBadges.Any(badge => badge.Part.Kind == request.Part.Kind &&
            badge.Part.Text.Equals(request.Part.Text, StringComparison.OrdinalIgnoreCase)))
            SearchBadges.Add(new SearchBadgeViewModel(request.Part));
        OnPropertyChanged(nameof(HasSearchBadges));
        ApplyFilter();
    }
    [RelayCommand]
    private void RemoveSearchBadge(SearchBadgeViewModel badge)
    {
        SearchBadges.Remove(badge);
        OnPropertyChanged(nameof(HasSearchBadges));
        ApplyFilter();
    }
    [RelayCommand]
    private void ToggleSearchBadgeExclusion(SearchBadgeViewModel badge)
    {
        badge.IsExcluded = !badge.IsExcluded;
        ApplyFilter();
    }
    private bool MatchesBadges(WebSocketLog entry)
    {
        bool Has(SearchBadgeViewModel badge) => entry.Parts.Any(part => part.Kind == badge.Part.Kind &&
            part.Text.Equals(badge.Part.Text, StringComparison.OrdinalIgnoreCase));
        return !SearchBadges.Where(badge => badge.IsExcluded).Any(Has)
            && SearchBadges.Where(badge => !badge.IsExcluded).GroupBy(badge => badge.Part.Kind).All(group => group.Any(Has));
    }
    public async Task ShowCopyNoticeAsync()
    {
        var version = ++_copyNoticeVersion;
        CopyNotice = "Скопировано";
        await Task.Delay(2000);
        if (!_closed && version == _copyNoticeVersion) CopyNotice = string.Empty;
    }

    private bool _updatingTypes;
    private Func<string, bool>? _typePreset;
    private string? _typePresetName;
    private readonly Dictionary<string, bool?> _savedTypeStates = new();
    private readonly HashSet<string> _includedTypes = new();
    private readonly HashSet<string> _excludedTypes = new();
    public ObservableCollection<WebSocketLog> Messages { get; } = new();
    public ObservableCollection<LogTypeViewModel> LogTypes { get; } = new();
    public string CaptureDirectory => _service.CaptureDirectory;
    public string CountLabel => $"Показано: {Messages.Count:N0} · Всего: {_all.Count:N0}";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasServerError))]
    private string _status;
    public bool HasServerError => Status.StartsWith("Ошибка", StringComparison.Ordinal);
    [ObservableProperty] private string _query = string.Empty;
    [ObservableProperty]
    private WebSocketLog? _selectedMessage;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRawMessage))]
    private WebSocketLog? _rawMessage;
    public bool HasRawMessage => RawMessage is not null;

    [RelayCommand]
    private void ToggleRaw(WebSocketLog entry) => RawMessage = RawMessage == entry ? null : entry;

    public WebSocketViewModel(IWebSocketCaptureService service)
    {
        _service = service;
        _status = service.Status;
        _findTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _findTimer.Tick += (_, _) => { _findTimer.Stop(); RefreshFindMatches(); };
        _filterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _filterTimer.Tick += (_, _) => { _filterTimer.Stop(); ApplyFilter(); };
        service.Received += OnReceived;
        service.StatusChanged += OnStatus;
        service.TypeAdded += OnTypeAdded;
        foreach (var type in service.GetKnownTypes()) AddType(type);
        foreach (var entry in service.GetSnapshot().OrderBy(entry => entry.Id)) Add(entry);
    }

    partial void OnQueryChanged(string value)
    {
        _filterTimer.Stop();
        _filterTimer.Start();
    }

    private void OnReceived(WebSocketLog entry) => Dispatcher.UIThread.Post(() =>
    {
        if (!_closed) Add(entry);
    });
    private void OnStatus(string status) => Dispatcher.UIThread.Post(() =>
    {
        if (!_closed) Status = status;
    });

    private bool Matches(WebSocketLog entry) => !_excludedTypes.Contains(entry.Type)
        && (_typePreset is null || _typePreset(entry.Type))
        && (_includedTypes.Count == 0 || _includedTypes.Contains(entry.Type))
        && MatchesBadges(entry)
        && (string.IsNullOrWhiteSpace(Query) || entry.Text.Contains(Query, StringComparison.OrdinalIgnoreCase)
            || entry.Parts.Any(part => part.Text.Contains(Query, StringComparison.OrdinalIgnoreCase)));

    private void Add(WebSocketLog entry)
    {
        if (!_ids.Add(entry.Id)) return;
        _all.Add(entry);
        AddType(entry.Type);
        if (Matches(entry)) Messages.Add(entry);
        if (IsFindVisible) { _findTimer.Stop(); _findTimer.Start(); }
        OnPropertyChanged(nameof(CountLabel));
    }

    private void OnTypeAdded(string type) => Dispatcher.UIThread.Post(() =>
    {
        if (!_closed) AddType(type);
    });

    private void AddType(string name)
    {
        if (LogTypes.Any(type => type.Type == name)) return;
        var type = new LogTypeViewModel(name, OnTypeChanged);
        var updating = _updatingTypes;
        _updatingTypes = true;
        type.IsSelected = _savedTypeStates.TryGetValue(name, out var selected) ? selected : _typePreset?.Invoke(name) ?? false;
        var index = 0;
        while (index < LogTypes.Count && string.CompareOrdinal(LogTypes[index].Type, name) < 0) index++;
        LogTypes.Insert(index, type);
        _updatingTypes = updating;
        if (!updating) RefreshTypeSets();
    }

    private static bool IsIcType(string type) =>
        type is "SAY" or "ATTACK" or "WHISPER" or "RADIO" or "EMOTE" or "ANOUNCE" or "PRAY" or "PDA";

    [RelayCommand]
    private void ClearTypeFilters() => SetTypePreset(null);

    [RelayCommand]
    private void FilterIc() => SetTypePreset(IsIcType, "IC");

    [RelayCommand]
    private void FilterOoc() => SetTypePreset(type => !IsIcType(type) && type is not ("ACCESS" or "AI")
        && !type.StartsWith("MISC", StringComparison.Ordinal) && !type.StartsWith("DEBUG", StringComparison.Ordinal), "OOC");

    private void SetTypePreset(Func<string, bool>? preset, string? name = null)
    {
        _typePreset = preset;
        _typePresetName = name;
        _savedTypeStates.Clear();
        _updatingTypes = true;
        foreach (var type in LogTypes) type.IsSelected = preset?.Invoke(type.Type) ?? false;
        _updatingTypes = false;
        RefreshTypeSets();
        ApplyFilter();
    }

    private void OnTypeChanged()
    {
        if (_updatingTypes) return;
        _typePreset = null;
        _typePresetName = null;
        RefreshTypeSets();
        ApplyFilter();
    }

    private void RefreshTypeSets()
    {
        _includedTypes.Clear();
        _excludedTypes.Clear();
        foreach (var type in LogTypes) _savedTypeStates[type.Type] = type.IsSelected;
        foreach (var pair in _savedTypeStates)
        {
            if (pair.Value == true) _includedTypes.Add(pair.Key);
            else if (pair.Value is null) _excludedTypes.Add(pair.Key);
        }
    }

    private void ApplyFilter()
    {
        var selected = SelectedMessage;
        Messages.Clear();
        foreach (var entry in _all)
            if (Matches(entry)) Messages.Add(entry);
        SelectedMessage = selected is not null && Messages.Contains(selected) ? selected : null;
        if (RawMessage is not null && !Messages.Contains(RawMessage)) RawMessage = null;
        RefreshFindMatches();
        OnPropertyChanged(nameof(CountLabel));
    }

    public WebSocketWindowSettings CaptureSettings()
    {
        RefreshTypeSets();
        return new WebSocketWindowSettings
        {
            Query = Query,
            FindText = FindText,
            IsFindVisible = IsFindVisible,
            TypePreset = _typePresetName,
            TypeFilters = _savedTypeStates.Where(pair => pair.Value is true or null).ToDictionary(pair => pair.Key, pair => pair.Value),
            Badges = SearchBadges.Select(badge => badge.FilterPart).ToArray()
        };
    }

    public void RestoreSettings(WebSocketWindowSettings settings)
    {
        _updatingTypes = true;
        _typePresetName = settings.TypePreset;
        _typePreset = settings.TypePreset switch
        {
            "IC" => IsIcType,
            "OOC" => type => !IsIcType(type) && type is not ("ACCESS" or "AI")
                && !type.StartsWith("MISC", StringComparison.Ordinal) && !type.StartsWith("DEBUG", StringComparison.Ordinal),
            null => null,
            _ => throw new ArgumentException("Неизвестный набор фильтров типов.")
        };
        _savedTypeStates.Clear();
        foreach (var pair in settings.TypeFilters) _savedTypeStates.Add(pair.Key, pair.Value);
        _service.RememberTypes(settings.TypeFilters.Keys);
        foreach (var name in _service.GetKnownTypes()) AddType(name);
        foreach (var type in LogTypes)
            type.IsSelected = _savedTypeStates.TryGetValue(type.Type, out var selected) ? selected : _typePreset?.Invoke(type.Type) ?? false;
        _updatingTypes = false;
        SearchBadges.Clear();
        foreach (var part in settings.Badges) SearchBadges.Add(new SearchBadgeViewModel(part) { IsExcluded = part.IsExcluded });
        OnPropertyChanged(nameof(HasSearchBadges));
        Query = settings.Query;
        FindText = settings.FindText;
        IsFindVisible = settings.IsFindVisible;
        RefreshTypeSets();
        ApplyFilter();
    }

    public void Close()
    {
        _closed = true;
        _findTimer.Stop();
        _filterTimer.Stop();
        _service.Received -= OnReceived;
        _service.StatusChanged -= OnStatus;
        _service.TypeAdded -= OnTypeAdded;
    }
}

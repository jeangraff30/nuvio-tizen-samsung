using System.Text.Json;
using Nuvio.Tizen.Core.Calendar;
using Nuvio.Tizen.Core.Diagnostics;
using Nuvio.Tizen.Core.Models;

namespace Nuvio.Tizen.Poc.UI;

public sealed partial class PocMainShell
{
    private const int CalendarFetchConcurrency = 3;
    private static readonly JsonSerializerOptions CalendarJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly SemaphoreSlim _calendarGate = new(CalendarFetchConcurrency, CalendarFetchConcurrency);
    private int _calendarRefreshInFlight;
    private int _calendarCacheProfileId = -1;
    private readonly Dictionary<string, CalendarSeriesCacheEntry> _calendarCacheById = new(StringComparer.OrdinalIgnoreCase);

    private string GetCalendarCacheFilePath(int profileId)
    {
        var dir = Path.Combine(
            global::Tizen.Applications.Application.Current.DirectoryInfo.Data,
            "cache");
        try { Directory.CreateDirectory(dir); } catch { }
        return Path.Combine(dir, $"calendar_cache_p{Math.Max(1, profileId)}.json");
    }

    private void LoadCalendarCacheIfNeeded(int profileId)
    {
        if (_calendarCacheProfileId == profileId && _calendarCacheById.Count > 0) return;
        _calendarCacheProfileId = profileId;
        _calendarCacheById.Clear();

        try
        {
            var path = GetCalendarCacheFilePath(profileId);
            if (!File.Exists(path)) return;
            var json = File.ReadAllText(path);
            var snap = JsonSerializer.Deserialize<CalendarCacheSnapshot>(json, CalendarJsonOpts);
            if (snap?.Series is null) return;
            foreach (var s in snap.Series)
            {
                if (!string.IsNullOrWhiteSpace(s.ContentId))
                {
                    _calendarCacheById[s.ContentId] = s;
                }
            }
        }
        catch (Exception ex)
        {
            NuvioDiagnosticsLog.Write("CALENDAR", $"Falha ao ler cache local: {ex.Message}");
        }
    }

    private void SaveCalendarCache(int profileId, long nowMs)
    {
        try
        {
            var snap = new CalendarCacheSnapshot
            {
                ProfileId = profileId,
                UpdatedAtMs = nowMs,
                Series = _calendarCacheById.Values.ToList()
            };
            var path = GetCalendarCacheFilePath(profileId);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(snap, CalendarJsonOpts));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            NuvioDiagnosticsLog.Write("CALENDAR", $"Falha ao salvar cache local: {ex.Message}");
        }
    }

    private void OpenCalendarView(bool forceRefresh = false)
    {
        var settings = _store.Current.Settings;
        var mode = string.Equals(settings.CalendarViewMode, "agenda", StringComparison.OrdinalIgnoreCase)
            ? CalendarViewMode.Agenda
            : CalendarViewMode.Month;

        _calendarView.SetViewMode(mode, notify: false);
        int profileId = _store.Current.ActiveProfileId;
        LoadCalendarCacheIfNeeded(profileId);

        PushCalendarStateToUi(isLoaded: _calendarCacheById.Count > 0, isRefreshing: false);
        _calendarView.EnsureRendered();

        _ = RefreshCalendarInBackgroundAsync(force: forceRefresh);
    }

    private void PushCalendarStateToUi(bool isLoaded, bool isRefreshing)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var zone = TimeZoneInfo.Local;
        var today = DateTime.Now.Date;
        var firstMonth = new DateTime(today.Year, today.Month, 1).AddMonths(-1);
        var horizon = today.AddDays(CalendarEngine.FutureHorizonDays);
        var agendaStart = today.AddDays(-CalendarEngine.PastAgendaDays);
        var watchedKeys = CalendarEngine.BuildWatchedEpisodeKeys(_store.Current.WatchedItems);

        List<CalendarSeriesCacheEntry> snapshot;
        lock (_calendarCacheById)
        {
            snapshot = _calendarCacheById.Values.ToList();
        }

        var allDays = CalendarEngine.BuildCalendarDays(snapshot, now, zone, firstMonth, horizon, watchedKeys);
        var daysByDate = new Dictionary<DateTime, CalendarDayBucket>(allDays.Count);
        foreach (var d in allDays) daysByDate[d.Date] = d;
        var agendaDays = allDays.Where(d => d.Date >= agendaStart).ToList();

        _calendarView.UpdateData(agendaDays, daysByDate, today, isLoaded, isRefreshing);
    }

    private async Task RefreshCalendarInBackgroundAsync(bool force)
    {
        if (Interlocked.CompareExchange(ref _calendarRefreshInFlight, 1, 0) != 0) return;

        int profileId = _store.Current.ActiveProfileId;
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        try
        {
            UiThreadDispatcher.Post(() => _calendarView.SetRefreshing(true));

            var targets = await Task.Run(() =>
            {
                LoadCalendarCacheIfNeeded(profileId);
                return CalendarEngine.BuildTargets(
                    _store.Current.LibraryItems,
                    _store.Current.WatchProgress,
                    _store.Current.WatchedItems,
                    nowMs,
                    limit: 60);
            }).ConfigureAwait(false);

            var dueTargets = new List<CalendarTarget>();
            lock (_calendarCacheById)
            {
                foreach (var t in targets)
                {
                    _calendarCacheById.TryGetValue(t.ContentId, out var existing);
                    if (force || CalendarEngine.IsDueForRefresh(existing, nowMs))
                    {
                        dueTargets.Add(t);
                    }
                }
            }

            if (dueTargets.Count == 0)
            {
                UiThreadDispatcher.Post(() => PushCalendarStateToUi(isLoaded: true, isRefreshing: false));
                return;
            }

            bool anyUpdated = false;
            var tasks = dueTargets.Select(async target =>
            {
                await _calendarGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    var meta = await FetchCalendarSeriesMetaAsync(target).ConfigureAwait(false);
                    if (meta is null || meta.Videos.Count == 0) return;

                    var entry = CalendarEngine.BuildCacheEntryFromMeta(target, meta, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    lock (_calendarCacheById)
                    {
                        _calendarCacheById[entry.ContentId] = entry;
                    }
                    anyUpdated = true;
                }
                catch { }
                finally
                {
                    _calendarGate.Release();
                }
            }).ToList();

            await Task.WhenAll(tasks).ConfigureAwait(false);

            if (anyUpdated)
            {
                lock (_calendarCacheById)
                {
                    SaveCalendarCache(profileId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                }
            }

            UiThreadDispatcher.Post(() => PushCalendarStateToUi(isLoaded: true, isRefreshing: false));
        }
        catch (Exception ex)
        {
            NuvioDiagnosticsLog.Write("CALENDAR", $"Erro ao atualizar calendário: {ex.Message}");
            UiThreadDispatcher.Post(() => PushCalendarStateToUi(isLoaded: true, isRefreshing: false));
        }
        finally
        {
            Interlocked.Exchange(ref _calendarRefreshInFlight, 0);
        }
    }

    private async Task<MetaDetail?> FetchCalendarSeriesMetaAsync(CalendarTarget target)
    {
        if (string.IsNullOrWhiteSpace(target.ContentId)) return null;

        // 1. Tenta o addon de origem da série (se conhecido)
        if (!string.IsNullOrWhiteSpace(target.AddonBaseUrl))
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                var meta = await _addons.FetchMetaAsync(target.AddonBaseUrl, "series", target.ContentId, cts.Token).ConfigureAwait(false);
                if (meta is not null && meta.Videos.Count > 0) return meta;
            }
            catch { }
        }

        // 2. Fallback padrão: Cinemeta (fonte rápida e consistente de datas de episódios)
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var meta = await _addons.FetchMetaAsync(CinemetaBaseUrl, "series", target.ContentId, cts.Token).ConfigureAwait(false);
            if (meta is not null && meta.Videos.Count > 0) return meta;
        }
        catch { }

        return null;
    }

    private void OnCalendarViewModeChanged(CalendarViewMode mode)
    {
        var value = mode == CalendarViewMode.Agenda ? "agenda" : "month";
        if (string.Equals(_store.Current.Settings.CalendarViewMode, value, StringComparison.OrdinalIgnoreCase)) return;
        OnUserSettingsChanged(_store.Current.Settings with { CalendarViewMode = value });
    }

    private void OnCalendarEpisodeActivated(CalendarEpisodeItem ep)
    {
        var item = new CatalogItem
        {
            Id = ep.ContentId,
            Type = string.IsNullOrWhiteSpace(ep.ContentType) ? "series" : ep.ContentType,
            Name = ep.SeriesName,
            Poster = ep.Poster,
            Background = ep.Background,
            Logo = ep.Logo
        };
        _ = OpenDetailAsync(item);
    }
}

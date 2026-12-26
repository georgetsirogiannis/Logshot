using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SQLite;
using Logshot.Models;

namespace Logshot.Services;

public class DatabaseService
{
    private sealed class EntityIdRow
    {
        [Column("Id")]
        public string Id { get; set; } = string.Empty;
    }

    private SQLiteAsyncConnection _db = null!;

    // This event tells our Supabase worker that new changes exist
    public event Action? OnDataChanged;

    public DatabaseService()
    {
    }

    private Task _writeQueue = Task.CompletedTask;
    private readonly object _queueLock = new();

    private Task<T> Enqueue<T>(Func<Task<T>> operation)
    {
        lock (_queueLock)
        {
            var task = _writeQueue.ContinueWith(_ => operation(), TaskScheduler.Default).Unwrap();
            _writeQueue = task;
            return task;
        }
    }

    public Task WaitForPendingWritesAsync()
    {
        lock (_queueLock)
            return _writeQueue;
    }

    public string GetDatabasePath() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "logshot.db");

    public async Task InitAsync()
    {
        if (_db is not null) return;

        string databasePath = GetDatabasePath();
        _db = new SQLiteAsyncConnection(databasePath);

        await _db.CreateTableAsync<Project>();
        await _db.CreateTableAsync<Day>();
        await _db.CreateTableAsync<Take>();
        await _db.CreateTableAsync<SyncQueueItem>(); // New outbox table

        await _db.ExecuteAsync("CREATE INDEX IF NOT EXISTS IX_Days_ProjectId_Active ON Days (ProjectId, IsDeleted)");
        await _db.ExecuteAsync("CREATE INDEX IF NOT EXISTS IX_Takes_DayId_SequenceOrder_Active ON Takes (DayId, SequenceOrder, IsDeleted)");
        await _db.ExecuteAsync("CREATE INDEX IF NOT EXISTS IX_SyncQueue_Entity ON SyncQueue (EntityType, EntityId)");
    }

    public async Task CloseAsync()
    {
        if (_db != null)
        {
            await _db.CloseAsync();
            _db = null!;
        }
    }

    public async Task ExportDatabaseToStreamAsync(Stream targetStream, string? specificProjectId)
    {
        await WaitForPendingWritesAsync();
        var sourcePath = GetDatabasePath();

        if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException($"Local database file not found at: {sourcePath}");
        }

        if (string.IsNullOrEmpty(specificProjectId))
        {
            await using var sourceStream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            await sourceStream.CopyToAsync(targetStream);
            await targetStream.FlushAsync();
        }
        else
        {
            var tempPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), $"export_{Guid.NewGuid():N}.db");
            try
            {
                File.Copy(sourcePath, tempPath, true);
                var tempDb = new SQLiteAsyncConnection(tempPath);
                await tempDb.ExecuteAsync("DELETE FROM Projects WHERE Id != ?", specificProjectId);
                await tempDb.ExecuteAsync("DELETE FROM Days WHERE ProjectId != ?", specificProjectId);
                await tempDb.ExecuteAsync("DELETE FROM Takes WHERE DayId NOT IN (SELECT Id FROM Days WHERE ProjectId = ?)", specificProjectId);
                await tempDb.ExecuteAsync("DELETE FROM SyncQueue"); // Don't carry over sync outbox for single exports
                await tempDb.ExecuteAsync("VACUUM"); // Shrinks the DB file footprint
                await tempDb.CloseAsync();

                await using var tempStream = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                await tempStream.CopyToAsync(targetStream);
                await targetStream.FlushAsync();
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }
    }

    public async Task ExportDatabaseAsync(string destPath, string? specificProjectId)
    {
        await using var fileStream = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
        await ExportDatabaseToStreamAsync(fileStream, specificProjectId);
    }

    public async Task<(bool isValid, string summaryMessage)> GetImportSummaryAsync(string importPath)
    {
        var importDb = new SQLiteAsyncConnection(importPath);
        int importedTakeCount = 0;
        int importedProjectCount = 0;

        try
        {
            importedTakeCount = await importDb.Table<Take>().CountAsync();
            importedProjectCount = await importDb.Table<Project>().CountAsync();
        }
        catch
        {
            await importDb.CloseAsync();
            return (false, "The selected file does not appear to be a valid Logshot database format.");
        }
        await importDb.CloseAsync();

        string msg = $"You are about to merge {importedProjectCount} project(s) and {importedTakeCount} take(s) into your current app.\n\n" +
                     $"Only new records (that don't already exist) will be added. Existing projects, days, and takes will remain untouched.\n\n" +
                     $"Do you want to proceed?";

        return (true, msg);
    }

    public async Task<(int addedProjects, int addedDays, int addedTakes)> MergeDatabaseAsync(string importPath)
    {
        // 1. Load imported data
        var importDb = new SQLiteAsyncConnection(importPath);
        List<Project> importedProjects;
        List<Day> importedDays;
        List<Take> importedTakes;

        try
        {
            importedProjects = await importDb.Table<Project>().ToListAsync();
            importedDays = await importDb.Table<Day>().ToListAsync();
            importedTakes = await importDb.Table<Take>().ToListAsync();
        }
        finally
        {
            await importDb.CloseAsync();
        }

        await InitAsync();

        var insertedSyncItems = new List<SyncQueueItem>();
        int addedProjects = 0;
        int addedDays = 0;
        int addedTakes = 0;

        // 2. Merge only new records (non-destructive)
        await _db.RunInTransactionAsync(tran =>
        {
            // Projects
            foreach (var p in importedProjects)
            {
                if (tran.Find<Project>(p.Id) == null)
                {
                    tran.Insert(p);
                    addedProjects++;
                    insertedSyncItems.Add(new SyncQueueItem { EntityType = "Project", EntityId = p.Id, Action = "Upsert" });
                }
            }

            // Days
            foreach (var d in importedDays)
            {
                if (tran.Find<Day>(d.Id) == null)
                {
                    tran.Insert(d);
                    addedDays++;
                    insertedSyncItems.Add(new SyncQueueItem { EntityType = "Day", EntityId = d.Id, Action = "Upsert" });
                }
            }

            // Takes
            foreach (var t in importedTakes)
            {
                if (tran.Find<Take>(t.Id) == null)
                {
                    tran.Insert(t);
                    addedTakes++;
                    insertedSyncItems.Add(new SyncQueueItem { EntityType = "Take", EntityId = t.Id, Action = "Upsert" });
                }
            }
        });

        // 3. Queue only actually inserted items for cloud sync
        if (insertedSyncItems.Count > 0)
        {
            await _db.InsertAllAsync(insertedSyncItems);
            OnDataChanged?.Invoke();
        }

        return (addedProjects, addedDays, addedTakes);
    }

    private async Task QueueSyncAction(string entityType, string entityId, string action)
    {
        await _db.RunInTransactionAsync(tran =>
        {
            tran.Execute(
                "DELETE FROM SyncQueue WHERE EntityType = ? AND EntityId = ? AND Action = ?",
                entityType,
                entityId,
                action);
            tran.Insert(new SyncQueueItem
            {
                EntityType = entityType,
                EntityId = entityId,
                Action = action,
                QueuedAt = DateTime.UtcNow
            });
        });
        // Fire the event to reset the 3-second debounce timer
        OnDataChanged?.Invoke();
    }

    // --- CRUD OPERATIONS ---

    public Task<int> SaveTakeAsync(Take take)
    {
        return Enqueue(async () =>
        {
            await InitAsync();
            var result = await _db.InsertOrReplaceAsync(take);
            await QueueSyncAction("Take", take.Id, "Upsert");
            return result;
        });
    }

    public Task<int> SaveDayAsync(Day day)
    {
        return Enqueue(async () =>
        {
            await InitAsync();
            var result = await _db.InsertOrReplaceAsync(day);
            await QueueSyncAction("Day", day.Id, "Upsert");
            return result;
        });
    }

    public Task<int> SaveProjectAsync(Project project)
    {
        return Enqueue(async () =>
        {
            await InitAsync();
            var result = await _db.InsertOrReplaceAsync(project);
            await QueueSyncAction("Project", project.Id, "Upsert");
            return result;
        });
    }

    public Task<int> DeleteTakeAsync(Take take)
    {
        return Enqueue(async () =>
        {
            await InitAsync();
            take.IsDeleted = true;
            var result = await _db.UpdateAsync(take);
            await QueueSyncAction("Take", take.Id, "Upsert"); // Push the delete flag to cloud
            return result;
        });
    }

    public Task<int> DeleteDayAsync(Day day)
    {
        return Enqueue(async () =>
        {
            await InitAsync();
            int updated = 0;
            await _db.RunInTransactionAsync(tran =>
            {
                // Soft delete all takes for this day
                var takes = tran.Table<Take>().Where(t => t.DayId == day.Id).ToList();
                foreach (var t in takes)
                {
                    t.IsDeleted = true;
                    tran.Update(t);
                    tran.Insert(new SyncQueueItem { EntityType = "Take", EntityId = t.Id, Action = "Upsert" });
                }

                // Soft delete the day
                day.IsDeleted = true;
                updated = tran.Update(day);
                tran.Insert(new SyncQueueItem { EntityType = "Day", EntityId = day.Id, Action = "Upsert" });
            });

            OnDataChanged?.Invoke();
            return updated;
        });
    }

    public Task<int> DeleteProjectAsync(Project project)
    {
        return Enqueue(async () =>
        {
            await InitAsync();
            int updated = 0;
            await _db.RunInTransactionAsync(tran =>
            {
                var days = tran.Table<Day>().Where(d => d.ProjectId == project.Id).ToList();
                foreach (var d in days)
                {
                    var takes = tran.Table<Take>().Where(t => t.DayId == d.Id).ToList();
                    foreach (var t in takes)
                    {
                        t.IsDeleted = true;
                        tran.Update(t);
                        tran.Insert(new SyncQueueItem { EntityType = "Take", EntityId = t.Id, Action = "Upsert" });
                    }

                    d.IsDeleted = true;
                    tran.Update(d);
                    tran.Insert(new SyncQueueItem { EntityType = "Day", EntityId = d.Id, Action = "Upsert" });
                }

                project.IsDeleted = true;
                updated = tran.Update(project);
                tran.Insert(new SyncQueueItem { EntityType = "Project", EntityId = project.Id, Action = "Upsert" });
            });

            OnDataChanged?.Invoke();
            return updated;
        });
    }

    // --- NEW: Single Entity Retrievals for Sync Worker ---

    public async Task<Take> GetTakeAsync(string id) { await InitAsync(); return await _db.FindAsync<Take>(id); }
    public async Task<Day> GetDayAsync(string id) { await InitAsync(); return await _db.FindAsync<Day>(id); }
    public async Task<Project> GetProjectAsync(string id) { await InitAsync(); return await _db.FindAsync<Project>(id); }

    // --- OUTBOX QUEUE METHODS ---

    public async Task<HashSet<string>> GetPendingSyncEntityIdsAsync(string entityType)
    {
        await InitAsync();
        var rows = await _db.QueryAsync<EntityIdRow>(
            "SELECT DISTINCT EntityId AS Id FROM SyncQueue WHERE EntityType = ?",
            entityType);
        return rows.Select(r => r.Id).ToHashSet();
    }

    public async Task<int> GetLatestPendingSyncItemIdAsync()
    {
        await InitAsync();
        var latestItem = await _db.Table<SyncQueueItem>().OrderByDescending(x => x.Id).FirstOrDefaultAsync();
        return latestItem?.Id ?? 0;
    }

    public async Task<List<SyncQueueItem>> GetPendingSyncItemsAsync(int afterId, int throughId, int limit)
    {
        await InitAsync();
        return await _db.QueryAsync<SyncQueueItem>(
            "SELECT * FROM SyncQueue WHERE Id > ? AND Id <= ? ORDER BY Id LIMIT ?",
            afterId,
            throughId,
            limit);
    }

    public async Task DeleteSyncItemAsync(SyncQueueItem item)
    {
        await InitAsync();
        await _db.DeleteAsync(item);
    }

    public async Task DeleteSyncItemsAsync(IEnumerable<SyncQueueItem> items)
    {
        await InitAsync();
        var itemsToDelete = items.ToList();
        if (itemsToDelete.Count == 0) return;

        await _db.RunInTransactionAsync(tran =>
        {
            foreach (var item in itemsToDelete)
            {
                tran.Delete(item);
            }
        });
    }

    public Task<List<Project>> GetProjectsByIdsAsync(IEnumerable<string> ids) => GetEntitiesByIdsAsync<Project>("Projects", ids);

    public Task<List<Day>> GetDaysByIdsAsync(IEnumerable<string> ids) => GetEntitiesByIdsAsync<Day>("Days", ids);

    public Task<List<Take>> GetTakesByIdsAsync(IEnumerable<string> ids) => GetEntitiesByIdsAsync<Take>("Takes", ids);

    private async Task<List<T>> GetEntitiesByIdsAsync<T>(string tableName, IEnumerable<string> entityIds) where T : new()
    {
        await InitAsync();

        var ids = entityIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList();
        var entities = new List<T>();
        const int batchSize = 500;

        for (int offset = 0; offset < ids.Count; offset += batchSize)
        {
            var batch = ids.Skip(offset).Take(batchSize).ToList();
            var placeholders = string.Join(",", Enumerable.Repeat("?", batch.Count));
            entities.AddRange(await _db.QueryAsync<T>(
                $"SELECT * FROM {tableName} WHERE Id IN ({placeholders})",
                batch.Cast<object>().ToArray()));
        }

        return entities;
    }

    public async Task<int> EnqueueAllExistingDataForSyncAsync()
    {
        await InitAsync();

        var projects = await _db.QueryAsync<EntityIdRow>("SELECT Id FROM Projects");
        var days = await _db.QueryAsync<EntityIdRow>("SELECT Id FROM Days");
        var takes = await _db.QueryAsync<EntityIdRow>("SELECT Id FROM Takes");

        var syncItems = new List<SyncQueueItem>(projects.Count + days.Count + takes.Count);
        syncItems.AddRange(projects.Select(p => new SyncQueueItem { EntityType = "Project", EntityId = p.Id, Action = "Upsert" }));
        syncItems.AddRange(days.Select(d => new SyncQueueItem { EntityType = "Day", EntityId = d.Id, Action = "Upsert" }));
        syncItems.AddRange(takes.Select(t => new SyncQueueItem { EntityType = "Take", EntityId = t.Id, Action = "Upsert" }));

        if (syncItems.Count > 0)
        {
            await _db.InsertAllAsync(syncItems);
        }

        return syncItems.Count;
    }

    // --- EXISTING QUERY OPERATIONS ---

    public async Task<List<Take>> GetTakesForDayAsync(string dayId)
    {
        await InitAsync();
        return await _db.Table<Take>().Where(t => t.DayId == dayId && !t.IsDeleted).OrderBy(t => t.SequenceOrder).ToListAsync();
    }

    public async Task<List<Take>> GetTakesForProjectAsync(string projectId)
    {
        await InitAsync();
        var days = await _db.Table<Day>().Where(d => d.ProjectId == projectId && !d.IsDeleted).ToListAsync();
        var dayIds = days.Select(d => d.Id).ToList();

        if (dayIds.Count == 0) return new List<Take>();

        var placeholders = string.Join(",", Enumerable.Repeat("?", dayIds.Count));
        var takes = await _db.QueryAsync<Take>(
            $"SELECT * FROM Takes WHERE IsDeleted = 0 AND DayId IN ({placeholders}) ORDER BY CreatedAt",
            dayIds.Cast<object>().ToArray());

        return takes;
    }

    public static List<string> GetTokens(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return new List<string>();
        char[] separators = new[] { '\r', '\n', ' ', ',', '-' };
        return input.Split(separators, StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.Trim())
                    .Where(s => !string.IsNullOrEmpty(s))
                    .ToList();
    }

    public async Task<List<Take>> GetTakesForEpisodeSceneAsync(string projectId, string episode, string scene)
    {
        await InitAsync();
        var allProjectTakes = await GetTakesForProjectAsync(projectId);

        var queryEpisodes = GetTokens(episode);
        var queryScenes = GetTokens(scene);

        return allProjectTakes
            .Where(t =>
            {
                var takeEpisodes = GetTokens(t.Episode);
                var takeScenes = GetTokens(t.Scene);

                // BUG FIX: Removed '!takeEpisodes.Any()' and '!takeScenes.Any()' so empty fields do not falsely match.
                bool episodeMatch = !queryEpisodes.Any() || takeEpisodes.Intersect(queryEpisodes, StringComparer.OrdinalIgnoreCase).Any();
                bool sceneMatch = !queryScenes.Any() || takeScenes.Intersect(queryScenes, StringComparer.OrdinalIgnoreCase).Any();

                return episodeMatch && sceneMatch;
            })
            .OrderByDescending(t => t.CreatedAt)
            .ToList();
    }

    public async Task<List<Day>> GetDaysForProjectAsync(string projectId)
    {
        await InitAsync();
        return await _db.Table<Day>().Where(d => d.ProjectId == projectId && !d.IsDeleted).OrderByDescending(d => d.CalendarDate).ToListAsync();
    }

    public async Task<List<Day>> GetDaysForProjectsAsync(IEnumerable<string> projectIds)
    {
        await InitAsync();

        var ids = projectIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList();
        var days = new List<Day>();
        const int batchSize = 500;

        for (int offset = 0; offset < ids.Count; offset += batchSize)
        {
            var batch = ids.Skip(offset).Take(batchSize).ToList();
            var placeholders = string.Join(",", Enumerable.Repeat("?", batch.Count));
            var batchDays = await _db.QueryAsync<Day>(
                $"SELECT * FROM Days WHERE IsDeleted = 0 AND ProjectId IN ({placeholders}) ORDER BY ProjectId, CalendarDate DESC",
                batch.Cast<object>().ToArray());
            days.AddRange(batchDays);
        }

        return days;
    }

    public async Task<List<Project>> GetAllProjectsAsync()
    {
        await InitAsync();
        return await _db.Table<Project>().Where(p => !p.IsDeleted).OrderBy(p => p.Name).ToListAsync();
    }

    /// <summary>
    /// Saves cloud data received from Supabase directly into SQLite without 
    /// re-queueing to SyncQueue, preventing infinite sync loops.
    /// Makes sure to insert or replace existing records based on their primary keys.
    /// Deleted records are also updated in the local database to reflect their deleted status.
    /// </summary>
    public Task<(int updatedProjects, int updatedDays, int updatedTakes)> SaveCloudDataAsync(
        List<Project> projects, List<Day> days, List<Take> takes)
    {
        return Enqueue(async () =>
        {
            await InitAsync();
            int updatedProjects = 0, updatedDays = 0, updatedTakes = 0;

            // Fetch pending sync items to protect local un-synced data from being overwritten by stale cloud data
            var pendingItems = await _db.Table<SyncQueueItem>().ToListAsync();
            var pendingProjectIds = pendingItems.Where(i => i.EntityType == "Project").Select(i => i.EntityId).ToHashSet();
            var pendingDayIds = pendingItems.Where(i => i.EntityType == "Day").Select(i => i.EntityId).ToHashSet();
            var pendingTakeIds = pendingItems.Where(i => i.EntityType == "Take").Select(i => i.EntityId).ToHashSet();

            await _db.RunInTransactionAsync(tran =>
            {
                foreach (var p in projects)
                {
                    if (!pendingProjectIds.Contains(p.Id))
                    {
                        tran.InsertOrReplace(p);
                        updatedProjects++;
                    }
                }

                foreach (var d in days)
                {
                    if (!pendingDayIds.Contains(d.Id))
                    {
                        tran.InsertOrReplace(d);
                        updatedDays++;
                    }
                }

                foreach (var t in takes)
                {
                    if (!pendingTakeIds.Contains(t.Id))
                    {
                        tran.InsertOrReplace(t);
                        updatedTakes++;
                    }
                }
            });

            return (updatedProjects, updatedDays, updatedTakes);
        });
    }
}
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Logshot.Services;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Logshot.ViewModels;

public partial class MainViewModel : ViewModelBase
{
    private readonly DatabaseService _databaseService;
    private readonly SupabaseService _supabaseService;
    private int _cloudMergeScheduled;

    public DatabaseService DatabaseService => _databaseService;
    public static string? PlatformVersion { get; set; }

    public string AppVersion =>
        $"v{PlatformVersion ?? (Assembly.GetEntryAssembly() ?? typeof(MainViewModel).Assembly).GetName().Version?.ToString(3)}";

    public void BeginTextEditing() => _supabaseService.BeginTextEditing();

    public void EndTextEditing() => _supabaseService.EndTextEditing();

    [ObservableProperty]
    private AppViewModel _appViewModel;

    [ObservableProperty]
    private bool _isInitialized = false;

    [ObservableProperty]
    private string _statusMessage = "Initializing...";

    // Phase 4: Responsive layout trigger.
    [ObservableProperty]
    private bool _isMobileLayout = false;

    [ObservableProperty]
    private bool _isSidebarOpen = true;

    // --- Autocorrection State ---
    [ObservableProperty]
    private bool _isAutocorrectEnabled;

    [ObservableProperty]
    private bool _isSmartRenumberingOnReorderEnabled = true;

    partial void OnIsSmartRenumberingOnReorderEnabledChanged(bool value)
    {
        AutocorrectionManager.Instance.SetSmartRenumberingOnReorderEnabled(value);
    }

    partial void OnIsAutocorrectEnabledChanged(bool value)
    {
        AutocorrectionManager.Instance.SaveSettings(value, AutocorrectionManager.Instance.CustomDictionaryText);
    }

    [ObservableProperty]
    private bool _isCustomDictModalOpen = false;

    [ObservableProperty]
    private string _customDictText = string.Empty;

    [RelayCommand]
    public void OpenCustomDict()
    {
        CustomDictText = AutocorrectionManager.Instance.CustomDictionaryText;
        IsCustomDictModalOpen = true;
    }

    [RelayCommand]
    public void SaveCustomDict()
    {
        AutocorrectionManager.Instance.SaveSettings(IsAutocorrectEnabled, CustomDictText);
        IsCustomDictModalOpen = false;
    }

    [RelayCommand]
    public void CancelCustomDict()
    {
        IsCustomDictModalOpen = false;
    }

    // --- Info / Settings View State ---
    [ObservableProperty]
    private bool _isInfoViewOpen = false;

    [RelayCommand]
    public void ToggleInfoView()
    {
        IsInfoViewOpen = !IsInfoViewOpen;
    }

    [RelayCommand]
    public void CloseInfoView()
    {
        IsInfoViewOpen = false;
    }

    // --- Database Export / Import State ---

    [ObservableProperty]
    private int _selectedExportTargetIndex = 0;

    public System.Collections.ObjectModel.ObservableCollection<string> ExportTargets { get; } = new();

    public Action? RequestExportDbFilePicker;
    public Action? RequestImportDbFilePicker;

    [ObservableProperty]
    private bool _isImportConfirmOpen = false;

    [ObservableProperty]
    private string _importWarningMessage = string.Empty;

    private string _pendingImportPath = string.Empty;

    private bool _isImportResultOpen = false;
    public bool IsImportResultOpen
    {
        get => _isImportResultOpen;
        set => SetProperty(ref _isImportResultOpen, value);
    }

    private string _importResultTitle = string.Empty;
    public string ImportResultTitle
    {
        get => _importResultTitle;
        set => SetProperty(ref _importResultTitle, value);
    }

    private string _importResultMessage = string.Empty;
    public string ImportResultMessage
    {
        get => _importResultMessage;
        set => SetProperty(ref _importResultMessage, value);
    }

    private IRelayCommand? _closeImportResultCommand;
    public IRelayCommand CloseImportResultCommand => _closeImportResultCommand ??= new RelayCommand(CloseImportResult);

    public void CloseImportResult()
    {
        IsImportResultOpen = false;
    }

    [RelayCommand]
    public void ExportDatabase() => RequestExportDbFilePicker?.Invoke();

    [RelayCommand]
    public void ImportDatabase() => RequestImportDbFilePicker?.Invoke();

    partial void OnIsInfoViewOpenChanged(bool value)
    {
        if (value)
        {
            ExportTargets.Clear();
            ExportTargets.Add("All Projects");
            foreach (var proj in AppViewModel.Projects)
            {
                ExportTargets.Add($"Project: {proj.Name}");
            }
            SelectedExportTargetIndex = 0;
        }
    }

    public async Task ProcessExportDbAsync(IStorageFile file)
    {
        AppViewModel.LoadingMessage = "Exporting database...";
        AppViewModel.IsLoading = true;
        try
        {
            string? targetProjectId = null;
            if (SelectedExportTargetIndex > 0 && SelectedExportTargetIndex <= AppViewModel.Projects.Count)
            {
                targetProjectId = AppViewModel.Projects[SelectedExportTargetIndex - 1].Id;
            }

            await using (var stream = await file.OpenWriteAsync())
            {
                // Only truncate if the stream supports seeking (prevents NotSupportedException on Android)
                if (stream.CanSeek)
                {
                    stream.SetLength(0);
                }

                await _databaseService.ExportDatabaseToStreamAsync(stream, targetProjectId);
                await stream.FlushAsync();
            }

            StatusMessage = "Database exported successfully.";

            // Show a visual success popup on screen
            ImportResultTitle = "Database Export Successful";
            ImportResultMessage = "The database was successfully exported to the selected file.";
            IsImportResultOpen = true;
        }
        catch (Exception ex)
        {
            StatusMessage = $"Export Failed: {ex.Message}";

            // If an error occurs, show an explicit popup displaying the exact cause
            ImportResultTitle = "Database Export Failed";
            ImportResultMessage = $"An error occurred while exporting the database:\n\n{ex.Message}";
            IsImportResultOpen = true;
        }
        finally
        {
            AppViewModel.IsLoading = false;
        }
    }

    public async Task ProcessExportDbAsync(string destPath)
    {
        AppViewModel.LoadingMessage = "Exporting database...";
        AppViewModel.IsLoading = true;
        try
        {
            string? targetProjectId = null;
            if (SelectedExportTargetIndex > 0 && SelectedExportTargetIndex <= AppViewModel.Projects.Count)
            {
                targetProjectId = AppViewModel.Projects[SelectedExportTargetIndex - 1].Id;
            }
            await _databaseService.ExportDatabaseAsync(destPath, targetProjectId);
            StatusMessage = "Database exported successfully.";
        }
        catch (Exception ex) { StatusMessage = $"Export Failed: {ex.Message}"; }
        finally { AppViewModel.IsLoading = false; }
    }

    public async Task ProcessImportDbAsync(IStorageFile file)
    {
        AppViewModel.LoadingMessage = "Analyzing import...";
        AppViewModel.IsLoading = true;
        try
        {
            var tempImportPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), $"import_staging_{Guid.NewGuid():N}.db");
            await using (var sourceStream = await file.OpenReadAsync())
            await using (var destStream = File.Create(tempImportPath))
            {
                await sourceStream.CopyToAsync(destStream);
            }

            var (isValid, summaryMsg) = await _databaseService.GetImportSummaryAsync(tempImportPath);
            _pendingImportPath = tempImportPath;

            if (isValid)
            {
                ImportWarningMessage = summaryMsg;
                IsImportConfirmOpen = true; // Always show the merge confirmation
            }
            else
            {
                try { File.Delete(tempImportPath); } catch { }
                _pendingImportPath = string.Empty;
                StatusMessage = "Import Failed: " + summaryMsg;
                ImportResultTitle = "Database Merge Failed";
                ImportResultMessage = summaryMsg;
                IsImportResultOpen = true;
            }
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrEmpty(_pendingImportPath))
            {
                try { File.Delete(_pendingImportPath); } catch { }
                _pendingImportPath = string.Empty;
            }
            StatusMessage = $"Import Check Failed: {ex.Message}";
            ImportResultTitle = "Database Merge Failed";
            ImportResultMessage = $"Could not open or read the imported database file.\n\nReason:\n{ex.Message}";
            IsImportResultOpen = true;
        }
        finally { AppViewModel.IsLoading = false; }
    }

    public async Task ProcessImportDbAsync(string sourcePath)
    {
        AppViewModel.LoadingMessage = "Analyzing import...";
        AppViewModel.IsLoading = true;
        try
        {
            var (isValid, summaryMsg) = await _databaseService.GetImportSummaryAsync(sourcePath);
            _pendingImportPath = sourcePath;

            if (isValid)
            {
                ImportWarningMessage = summaryMsg;
                IsImportConfirmOpen = true; // Always show the merge confirmation
            }
            else
            {
                StatusMessage = "Import Failed: " + summaryMsg;
                ImportResultTitle = "Database Merge Failed";
                ImportResultMessage = summaryMsg;
                IsImportResultOpen = true;
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Import Check Failed: {ex.Message}";
            ImportResultTitle = "Database Merge Failed";
            ImportResultMessage = $"Could not open or read the imported database file.\n\nReason:\n{ex.Message}";
            IsImportResultOpen = true;
        }
        finally { AppViewModel.IsLoading = false; }
    }

    [RelayCommand]
    public async Task ConfirmImport()
    {
        IsImportConfirmOpen = false;
        AppViewModel.LoadingMessage = "Merging database...";
        AppViewModel.IsLoading = true;
        try
        {
            await ExecuteImport();
        }
        catch (Exception ex)
        {
            StatusMessage = $"Import Failed: {ex.Message}";
            ImportResultTitle = "Database Merge Failed";
            ImportResultMessage = $"An error occurred while merging data into your database.\n\nReason:\n{ex.Message}";
            IsImportResultOpen = true;
        }
        finally { AppViewModel.IsLoading = false; }
    }

    [RelayCommand]
    public void CancelImport()
    {
        IsImportConfirmOpen = false;
        if (!string.IsNullOrEmpty(_pendingImportPath))
        {
            try { File.Delete(_pendingImportPath); } catch { }
            _pendingImportPath = string.Empty;
        }
    }

    private async Task ExecuteImport()
    {
        if (string.IsNullOrEmpty(_pendingImportPath)) return;

        int addedProjects, addedDays, addedTakes;
        try
        {
            // Execute the safe merge instead of a file replacement and get added counts
            (addedProjects, addedDays, addedTakes) = await _databaseService.MergeDatabaseAsync(_pendingImportPath);
        }
        finally
        {
            try { File.Delete(_pendingImportPath); } catch { }
            _pendingImportPath = string.Empty;
        }

        // Force a full reload of the app state after DB merge
        await AppViewModel.LoadAllProjectsCommand.ExecuteAsync(null);
        AppViewModel.CurrentProject = null;
        AppViewModel.CurrentDay = null;

        StatusMessage = "Database merged successfully.";

        // Display completion result popup with exact breakdown
        ImportResultTitle = "Database Merge Successful";
        ImportResultMessage = $"The database merge completed successfully!\n\n" +
                               $"Added Data:\n" +
                               $"• Projects: {addedProjects}\n" +
                               $"• Days: {addedDays}\n" +
                               $"• Takes: {addedTakes}";
        IsImportResultOpen = true;
    }

    // --- Cloud Sync UI Properties ---
    [ObservableProperty]
    private string _syncIcon = SupabaseService.SyncIconPaths.Synced;

    [ObservableProperty]
    private string _syncIconColor = "#A1A1AA";

    [ObservableProperty]
    private string _syncText = "Waiting...";

    // --- AUTHENTICATION STATE ---
    [ObservableProperty]
    private bool _isLoggedIn = false;

    [ObservableProperty]
    private string _authEmail = string.Empty;

    private static string RememberedEmailPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "logshot_last_account.txt");

    private static string RememberedCredentialsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "logshot_credentials.bin");

    [ObservableProperty]
    private string _authPassword = string.Empty;

    [ObservableProperty]
    private bool _rememberCredentials;

    [ObservableProperty]
    private string _authErrorMessage = string.Empty;

    [ObservableProperty]
    private bool _isAuthLoading = false;

    [ObservableProperty]
    private bool _isLoginOverlayVisible = false;

    [ObservableProperty]
    private bool _isAccountCreationVisible = false;

    [ObservableProperty]
    private string _accountCreationErrorMessage = string.Empty;

    public Action? RequestOpenAccountCreation;
    public Action? RequestCloseAccountCreation;

    partial void OnRememberCredentialsChanged(bool value)
    {
        if (!value)
        {
            DeleteRememberedCredentials();
            DeleteRememberedEmail();
        }
    }

    [RelayCommand]
    public void ContinueOffline()
    {
        IsLoginOverlayVisible = false;
    }

    [RelayCommand]
    public void OpenLogin()
    {
        AuthErrorMessage = string.Empty;
        IsLoginOverlayVisible = true;
    }

    [RelayCommand]
    public void OpenAccountCreation()
    {
        AuthErrorMessage = string.Empty;
        AccountCreationErrorMessage = string.Empty;

        if (IsMobileLayout)
        {
            IsAccountCreationVisible = true;
        }
        else
        {
            RequestOpenAccountCreation?.Invoke();
        }
    }

    [RelayCommand]
    public void CloseAccountCreation()
    {
        IsAccountCreationVisible = false;
        RequestCloseAccountCreation?.Invoke();
    }

    [RelayCommand]
    public async Task SignIn()
    {
        IsAuthLoading = true;
        AuthErrorMessage = string.Empty;
        try
        {
            bool success = await _supabaseService.SignInAsync(AuthEmail, AuthPassword);
            if (success)
            {
                IsLoggedIn = true;
                SaveRememberedCredentials();
                IsLoginOverlayVisible = false;
                await ManualSyncCommand.ExecuteAsync(null);
            }
            else
            {
                IsLoginOverlayVisible = true;
                AuthErrorMessage = "Unable to sign in. Check your credentials or connection and try again.";
            }
        }
        catch (Exception ex)
        {
            IsLoginOverlayVisible = true;
            AuthErrorMessage = $"Unable to sign in: {ex.Message}";
        }
        finally
        {
            IsAuthLoading = false;
        }
    }

    [RelayCommand]
    public async Task SignUp()
    {
        IsAuthLoading = true;
        AuthErrorMessage = string.Empty;
        try
        {
            var result = await _supabaseService.SignUpAsync(AuthEmail, AuthPassword);
            if (result == SignUpResult.SignedIn)
            {
                IsLoggedIn = true;
                SaveRememberedCredentials();
                IsLoginOverlayVisible = false;
                await ManualSyncCommand.ExecuteAsync(null);
            }
            else if (result == SignUpResult.VerificationRequired)
            {
                IsLoggedIn = false;
                AuthPassword = string.Empty;
                AccountCreationErrorMessage = $"Account created. Supabase sent a verification email to {AuthEmail}. Click the link in that email, then sign in to sync your work.";
                IsAccountCreationVisible = false;
                RequestCloseAccountCreation?.Invoke();
                OpenLogin();
                AuthErrorMessage = "Verify your email using the Supabase email, then sign in.";
            }
            else
            {
                AccountCreationErrorMessage = "Unable to create an account. Check the email and password and try again.";
            }
        }
        catch (Exception ex)
        {
            AccountCreationErrorMessage = $"Unable to create an account: {ex.Message}";
        }
        finally
        {
            IsAuthLoading = false;
        }
    }

    [RelayCommand]
    public async Task SignOut()
    {
        try
        {
            await _supabaseService.SignOutAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"SignOut Error: {ex.Message}");
        }

        IsLoggedIn = false;
        AuthEmail = string.Empty;
        AuthPassword = string.Empty;
        DeleteRememberedEmail();
        DeleteRememberedCredentials();

        AppViewModel.CurrentProject = null;
        AppViewModel.CurrentDay = null;
        IsLoginOverlayVisible = true;
    }

    partial void OnIsMobileLayoutChanged(bool value)
    {
        IsSidebarOpen = !value;
    }

    [RelayCommand]
    public void ToggleSidebar()
    {
        IsSidebarOpen = !IsSidebarOpen;
    }

    public MainViewModel(DatabaseService databaseService)
    {
        _databaseService = databaseService;
        _supabaseService = new SupabaseService(_databaseService);

        // Hook up the debounce sync trigger so it runs automatically in the background
        _databaseService.OnDataChanged += () => _supabaseService.TriggerSync();

        // Listen for status changes from the Sync Engine and update the UI securely
        _supabaseService.OnSyncStatusChanged += (iconPath, text) =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                SyncIcon = iconPath;
                SyncIconColor = (iconPath == SupabaseService.SyncIconPaths.Warning)
                    ? "#EAB308"
                    : "#A1A1AA";
                SyncText = text;
            });
        };

        // Listen for cloud pull events and perform non-intrusive in-place UI merge
        _supabaseService.OnCloudDataReceived += () =>
        {
            if (System.Threading.Interlocked.Exchange(ref _cloudMergeScheduled, 1) != 0)
                return;

            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    await AppViewModel.MergeCloudDataAsync();
                }
                finally
                {
                    System.Threading.Interlocked.Exchange(ref _cloudMergeScheduled, 0);
                }
            });
        };

        IsAutocorrectEnabled = AutocorrectionManager.Instance.IsEnabled;
        _isSmartRenumberingOnReorderEnabled = AutocorrectionManager.Instance.SmartRenumberingOnReorderEnabled;

        _appViewModel = new AppViewModel(databaseService);
        LoadRememberedEmail();
        LoadRememberedCredentials();
    }

    private void LoadRememberedCredentials()
    {
        try
        {
            if (!File.Exists(RememberedCredentialsPath))
                return;

            byte[] json;
            var bytes = File.ReadAllBytes(RememberedCredentialsPath);

            if (OperatingSystem.IsWindows())
            {
                json = ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser);
            }
            else
            {
                // Fallback for Android / non-Windows where DPAPI is unavailable
                json = bytes;
            }

            var credentials = JsonSerializer.Deserialize<RememberedCredentials>(json);
            if (credentials is null || string.IsNullOrWhiteSpace(credentials.Email) || string.IsNullOrEmpty(credentials.Password))
                return;

            AuthEmail = credentials.Email;
            AuthPassword = credentials.Password;
            RememberCredentials = true;
        }
        catch (Exception ex)
        {
            DeleteRememberedCredentials();
            System.Diagnostics.Debug.WriteLine($"Could not load remembered credentials: {ex.Message}");
        }
    }

    private void SaveRememberedCredentials()
    {
        if (!RememberCredentials || string.IsNullOrWhiteSpace(AuthEmail) || string.IsNullOrEmpty(AuthPassword))
            return;

        try
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(new RememberedCredentials(AuthEmail.Trim(), AuthPassword));
            byte[] dataToSave;

            if (OperatingSystem.IsWindows())
            {
                dataToSave = ProtectedData.Protect(json, null, DataProtectionScope.CurrentUser);
            }
            else
            {
                // Fallback for Android / non-Windows
                dataToSave = json;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(RememberedCredentialsPath)!);
            File.WriteAllBytes(RememberedCredentialsPath, dataToSave);
            SaveRememberedEmail();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Could not save remembered credentials: {ex.Message}");
        }
    }

    private void DeleteRememberedCredentials()
    {
        try
        {
            if (File.Exists(RememberedCredentialsPath))
                File.Delete(RememberedCredentialsPath);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Could not clear remembered credentials: {ex.Message}");
        }
    }

    private async Task TryAutoSignInAsync()
    {
        if (!RememberCredentials || string.IsNullOrWhiteSpace(AuthEmail) || string.IsNullOrEmpty(AuthPassword))
            return;

        // If not authenticated or current session is invalid/expired, sign in automatically
        if (!_supabaseService.IsAuthenticated)
        {
            await SignIn();
        }
    }

    private sealed record RememberedCredentials(string Email, string Password);

    private void LoadRememberedEmail()
    {
        try
        {
            if (File.Exists(RememberedEmailPath))
                AuthEmail = File.ReadAllText(RememberedEmailPath).Trim();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Could not load remembered account: {ex.Message}");
        }
    }

    private void SaveRememberedEmail()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(AuthEmail))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(RememberedEmailPath)!);
                File.WriteAllText(RememberedEmailPath, AuthEmail.Trim());
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Could not save remembered account: {ex.Message}");
        }
    }

    private void DeleteRememberedEmail()
    {
        try
        {
            if (File.Exists(RememberedEmailPath))
                File.Delete(RememberedEmailPath);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Could not clear remembered account: {ex.Message}");
        }
    }

    [RelayCommand]
    public async Task InitializeApplication()
    {
        PerformanceDiagnostics.Instance.Start("App.Startup");
        try
        {
            StatusMessage = "Loading application...";
            AppViewModel.LoadingMessage = "Loading projects...";

            // 1. Load Local UI First (Instant Startup)
            await AppViewModel.InitializeAppCommand.ExecuteAsync(null);

            IsInitialized = true;
            StatusMessage = "Ready";
            PerformanceDiagnostics.Instance.Stop("App.Startup");
            System.Diagnostics.Debug.WriteLine($"[PERF] Startup completed in {PerformanceDiagnostics.Instance.GetAverage("App.Startup"):F0}ms");

            // 2. Offload cloud connection to a background thread to prevent blocking
            _ = Task.Run(async () =>
            {
                try
                {
                    // Let the first usable frame render before network and backfill work begins.
                    await Task.Delay(1000);

                    string backfillMarker = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "logshot_backfill_done.txt");

                    if (!File.Exists(backfillMarker))
                    {
                        var localProjects = await _databaseService.GetAllProjectsAsync();
                        if (localProjects.Count > 0)
                        {
                            await _databaseService.EnqueueAllExistingDataForSyncAsync();
                        }
                        File.WriteAllText(backfillMarker, "done");
                    }

                    await _supabaseService.InitializeAsync();

                    // Recover session state for UI
                    Dispatcher.UIThread.Post(async () =>
                    {
                        IsLoggedIn = _supabaseService.IsAuthenticated;
                        if (IsLoggedIn && !string.IsNullOrWhiteSpace(_supabaseService.CurrentUserEmail))
                        {
                            AuthEmail = _supabaseService.CurrentUserEmail;
                            SaveRememberedEmail();
                        }
                        else if (RememberCredentials && !string.IsNullOrWhiteSpace(AuthEmail) && !string.IsNullOrWhiteSpace(AuthPassword))
                        {
                            // Stale session or cold start: automatically re-authenticate with saved credentials
                            await TryAutoSignInAsync();
                        }
                        else if (!IsLoggedIn)
                        {
                            IsLoginOverlayVisible = true;
                        }
                    });
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Background Sync Init Error: {ex.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            StatusMessage = $"Error: {ex.Message}";
            PerformanceDiagnostics.Instance.Stop("App.Startup");
        }
    }

    [RelayCommand]
    public async Task ManualSync()
    {
        await _supabaseService.ManualSyncAsync();
    }

    public async Task PrepareForShutdownAsync()
    {
        try
        {
            // 1. Flush any pending 250ms debounced text edits on the active day
            if (AppViewModel.CurrentDay != null)
            {
                await AppViewModel.CurrentDay.FlushPendingSaveAsync();

                var pendingTextSaves = AppViewModel.CurrentDay.Takes
                    .Where(t => t.HasPendingTextSave)
                    .Select(t => t.FlushPendingTextSaveAsync())
                    .ToList();

                if (pendingTextSaves.Count > 0)
                {
                    await Task.WhenAll(pendingTextSaves);
                }
            }

            // Also flush if the user edited a take inside EP/SC search results
            if (AppViewModel.IsSearchActive)
            {
                var pendingSearchSaves = AppViewModel.SearchResultGroups
                    .SelectMany(g => g.Takes)
                    .Where(t => t.HasPendingTextSave)
                    .Select(t => t.FlushPendingTextSaveAsync())
                    .ToList();

                if (pendingSearchSaves.Count > 0)
                {
                    await Task.WhenAll(pendingSearchSaves);
                }
            }

            // 2. Wait for all queued SQLite writes and SyncQueue inserts to finish
            await _databaseService.WaitForPendingWritesAsync();

            // 3. Push outbox changes to Supabase if anything is pending or currently syncing
            bool hasPendingSync = await _databaseService.GetLatestPendingSyncItemIdAsync() > 0
                                  || _supabaseService.IsSyncInProgress;

            if (hasPendingSync)
            {
                AppViewModel.LoadingMessage = "Syncing to cloud before closing...";
                AppViewModel.IsLoading = true;
                await Task.Yield();

                // Handle cold-start shutdown before the 1s delayed auto-login completed
                if (!_supabaseService.IsAuthenticated &&
                    RememberCredentials &&
                    !string.IsNullOrWhiteSpace(AuthEmail) &&
                    !string.IsNullOrWhiteSpace(AuthPassword))
                {
                    await TryAutoSignInAsync();
                }

                await _supabaseService.FlushAndPushBeforeShutdownAsync();
            }

            // 4. Cleanly close the SQLite connection before exit
            await _databaseService.CloseAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Shutdown preparation error: {ex.Message}");
        }
        finally
        {
            AppViewModel.IsLoading = false;
        }
    }
}
using System.IO;
using System.Text.Json;
using InstantTranslateWin.App.Models;

namespace InstantTranslateWin.App.Services;

public sealed class AppStateStore
{
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _stateFilePath;

    public AppStateStore()
    {
        var appDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "InstantTranslateWin"
        );

        Directory.CreateDirectory(appDir);
        _stateFilePath = Path.Combine(appDir, "app-state.json");
    }

    public async Task<AppState> LoadAsync()
    {
        if (!File.Exists(_stateFilePath))
        {
            return new AppState();
        }

        try
        {
            var fileInfo = new FileInfo(_stateFilePath);
            if (fileInfo.Length == 0)
            {
                BackupCorruptedStateFile("empty");
                return new AppState();
            }

            await using var stream = File.OpenRead(_stateFilePath);
            var state = await JsonSerializer.DeserializeAsync<AppState>(stream, _jsonOptions);
            return state ?? new AppState();
        }
        catch (JsonException ex)
        {
            AppDiagnostics.LogHandledException("AppStateStore.Load.JsonException", ex);
            BackupCorruptedStateFile("invalid-json");
            return new AppState();
        }
        catch (IOException ex)
        {
            AppDiagnostics.LogHandledException("AppStateStore.Load.IOException", ex);
            return new AppState();
        }
    }

    public async Task SaveAsync(AppState state)
    {
        var tempFilePath = _stateFilePath + ".tmp";
        var backupFilePath = _stateFilePath + ".bak";

        await using (var stream = File.Create(tempFilePath))
        {
            await JsonSerializer.SerializeAsync(stream, state, _jsonOptions);
            await stream.FlushAsync();
        }

        if (File.Exists(_stateFilePath))
        {
            File.Replace(tempFilePath, _stateFilePath, backupFilePath, ignoreMetadataErrors: true);
            return;
        }

        File.Move(tempFilePath, _stateFilePath);
    }

    private void BackupCorruptedStateFile(string reason)
    {
        try
        {
            if (!File.Exists(_stateFilePath))
            {
                return;
            }

            var backupPath = Path.Combine(
                Path.GetDirectoryName(_stateFilePath) ?? string.Empty,
                $"app-state.{reason}.{DateTime.Now:yyyyMMdd_HHmmss}.json"
            );

            File.Copy(_stateFilePath, backupPath, overwrite: true);
        }
        catch (Exception ex)
        {
            AppDiagnostics.LogHandledException("AppStateStore.BackupCorruptedStateFile", ex);
        }
    }
}

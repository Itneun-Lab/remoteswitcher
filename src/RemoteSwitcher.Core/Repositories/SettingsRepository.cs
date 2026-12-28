using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RemoteSwitcher.Core.Models;

namespace RemoteSwitcher.Core.Repositories;

public class SettingsRepository : ISettingsRepository
{
    private readonly string _filePath;
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    // Set when the file existed but could not be read: the app then runs on defaults, and saving those
    // would silently replace the user's real settings
    private bool _lastReadFailed;

    public SettingsRepository(string? customFilePath = null)
    {
        if (string.IsNullOrEmpty(customFilePath))
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string appDir = Path.Combine(appData, "RemoteSwitcher");
            Directory.CreateDirectory(appDir);
            _filePath = Path.Combine(appDir, "settings.json");
        }
        else
        {
            _filePath = customFilePath;
            string? dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
        }
    }

    public async Task<AppSettings> GetSettingsAsync()
    {
        await _semaphore.WaitAsync();
        try
        {
            _lastReadFailed = false;
            if (!File.Exists(_filePath))
                return new AppSettings();

            string json = await SafeFile.ReadAllTextWithRetryAsync(_filePath);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            return settings ?? new AppSettings();
        }
        catch (JsonException)
        {
            // Keep the damaged file aside before defaults get saved over it
            SafeFile.PreserveCorruptCopy(_filePath);
            return new AppSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still locked after retries: run with defaults for now, the file itself is untouched
            _lastReadFailed = true;
            return new AppSettings();
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public async Task SaveSettingsAsync(AppSettings settings)
    {
        await _semaphore.WaitAsync();
        try
        {
            if (_lastReadFailed)
            {
                throw new IOException("설정 파일을 읽지 못한 상태라 기존 설정을 보호하기 위해 저장하지 않았습니다. 앱을 다시 시작해주세요.");
            }

            string json = JsonSerializer.Serialize(settings, JsonOptions);
            await SafeFile.WriteAllTextAtomicAsync(_filePath, json);
        }
        finally
        {
            _semaphore.Release();
        }
    }
}

using System.Threading.Tasks;
using RemoteSwitcher.Core.Models;

namespace RemoteSwitcher.Core.Repositories;

public interface ISettingsRepository
{
    Task<AppSettings> GetSettingsAsync();
    Task SaveSettingsAsync(AppSettings settings);
}

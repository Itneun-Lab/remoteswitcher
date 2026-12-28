using System.Threading.Tasks;
using RemoteSwitcher.Core.Models;
using RemoteSwitcher.Core.Security;

namespace RemoteSwitcher.Core.Services;

public record ImportResult(int ImportedHostsCount, int ImportedGroupsCount, bool IsReplaced);

public interface IExportImportService
{
    Task ExportAsync(string targetFilePath, string password, ISecurityService currentLocalSecurityService);
    Task<ImportResult> ImportAsync(string sourceFilePath, string password, ISecurityService currentLocalSecurityService, bool replaceExisting = false);
}

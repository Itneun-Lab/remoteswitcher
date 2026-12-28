using RemoteSwitcher.App.Views;
using RemoteSwitcher.Core.Models;
using RemoteSwitcher.Core.Repositories;
using RemoteSwitcher.Core.Security;

namespace RemoteSwitcher.App.Controls;

/// <summary>
/// The password a session connects with: the stored one, else one typed for this session (cached in memory
/// so auto-reconnect does not prompt again), optionally saved.
/// </summary>
public sealed class SessionCredentials
{
    private readonly IHostProfileRepository? _repository;
    private string? _sessionPassword;
    private string? _passwordToSave;
    private string? _refusedStoredPassword;

    public SessionCredentials(IHostProfileRepository? repository)
    {
        _repository = repository;
    }

    public void Forget()
    {
        _sessionPassword = null;
        _passwordToSave = null;
        _refusedStoredPassword = null;
    }

    /// <summary>
    /// The remote PC refused the password: the next call asks again, even when it is the stored one. The stored
    /// value itself is left alone until a new password is saved.
    /// </summary>
    public void Reject(HostProfile profile)
    {
        Forget();
        _refusedStoredPassword = profile.EncryptedPassword;
    }

    /// <summary>Drops a password waiting to be saved, because the logon did not go through with it.</summary>
    public void DiscardPendingSave() => _passwordToSave = null;

    /// <summary>Saves a password held back by <c>saveAfterLogon</c>, now that a logon has succeeded.</summary>
    public void ConfirmLogon(HostProfile profile, ISecurityService securityService)
    {
        if (_passwordToSave is not { } password) return;

        _passwordToSave = null;
        Save(profile, securityService, password);
    }

    /// <param name="saveAfterLogon">Hold a "save password" choice until <see cref="ConfirmLogon"/> instead of saving at once.</param>
    /// <returns>The password, or null when the user cancelled the prompt.</returns>
    public string? GetOrPrompt(HostProfile profile, ISecurityService securityService, int port, bool saveAfterLogon = false)
    {
        if (!string.IsNullOrEmpty(profile.EncryptedPassword) && profile.EncryptedPassword != _refusedStoredPassword)
        {
            try
            {
                var decrypted = securityService.Decrypt(profile.EncryptedPassword);
                if (!string.IsNullOrEmpty(decrypted))
                {
                    _sessionPassword = decrypted;
                    return decrypted;
                }
            }
            catch { }
        }

        if (!string.IsNullOrEmpty(_sessionPassword))
        {
            return _sessionPassword;
        }

        var promptResult = System.Windows.Application.Current.Dispatcher.Invoke(() =>
        {
            var dlg = new PasswordPromptDialog(
                $"🔑 '{profile.Name}' 비밀번호 입력",
                $"호스트: {profile.Host}:{port}\n사용자: {profile.Username}\n\n연결에 사용할 비밀번호를 입력해주세요.",
                requireConfirm: false,
                showSaveOption: true)
            {
                Owner = System.Windows.Application.Current.MainWindow
            };
            bool? ok = dlg.ShowDialog();
            return (Success: ok == true, Password: dlg.Password, Save: dlg.SavePassword);
        });

        if (!promptResult.Success || string.IsNullOrEmpty(promptResult.Password))
        {
            return null;
        }

        _sessionPassword = promptResult.Password;
        _passwordToSave = null;

        if (promptResult.Save)
        {
            if (saveAfterLogon)
            {
                _passwordToSave = _sessionPassword;
            }
            else
            {
                Save(profile, securityService, _sessionPassword);
            }
        }

        return _sessionPassword;
    }

    private void Save(HostProfile profile, ISecurityService securityService, string password)
    {
        string name = profile.Name;
        try
        {
            string encryptedPassword = securityService.Encrypt(password);
            profile.EncryptedPassword = encryptedPassword;
            if (_repository != null)
            {
                var repository = _repository;
                var id = profile.Id;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        // Update only the password: this session's copy of the profile may be stale
                        // (e.g. moved to another group by drag-and-drop since the session was created)
                        await repository.UpdatePasswordAsync(id, encryptedPassword);
                    }
                    catch (Exception ex)
                    {
                        App.LogNote($"'{name}' 비밀번호 저장 실패: {ex.Message}");
                    }
                });
            }
        }
        catch (Exception ex)
        {
            App.LogNote($"'{name}' 비밀번호 저장 실패: {ex.Message}");
        }
    }
}

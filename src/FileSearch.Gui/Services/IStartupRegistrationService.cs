namespace FileSearch.Gui.Services;

public interface IStartupRegistrationService
{
    Task<bool> IsFileSearchStartupEnabledAsync();

    Task SetFileSearchStartupAsync(bool enabled);

    bool IsBackgroundStartupEnabled();

    void EnableBackgroundStartup();

    void DisableBackgroundStartup();
}

using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;

namespace FileSearch.Gui.Services;

public sealed class StartupRegistrationService : IStartupRegistrationService
{
    private readonly Func<string> _executablePathResolver;
    private static readonly bool IsPackaged = HasPackageIdentity();

    public StartupRegistrationService()
        : this(() => BackgroundIndexerProcessService.ResolveDefaultExecutablePath())
    {
    }

    internal StartupRegistrationService(Func<string> executablePathResolver)
    {
        _executablePathResolver = executablePathResolver;
    }

    private static bool HasPackageIdentity()
    {
        const int ErrorInsufficientBuffer = 122;
        uint length = 0;
        return GetCurrentPackageFullName(ref length, IntPtr.Zero) == ErrorInsufficientBuffer;
    }

    [DllImport("kernel32.dll")]
    private static extern int GetCurrentPackageFullName(ref uint packageFullNameLength, IntPtr packageFullName);

    internal static bool IsPackagedTrayActivation()
    {
        // Older Windows versions can activate the manifest task without passing its parameters.
        if (!IsPackaged) return false;
        try
        {
            return AppInstance.GetActivatedEventArgs() is StartupTaskActivatedEventArgs startup &&
                startup.TaskId == StartupRegistration.FileSearchTaskId;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or NotSupportedException)
        {
            // Missing activation details should never prevent a normal desktop launch.
            return false;
        }
    }

    private static string GuiPath => Path.Combine(AppContext.BaseDirectory, "FileSearch.Gui.exe");

    public async Task<bool> IsFileSearchStartupEnabledAsync()
    {
        if (IsPackaged)
        {
            var task = await StartupTask.GetAsync(StartupRegistration.FileSearchTaskId);
            return task.State is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy;
        }

        using var key = Registry.CurrentUser.OpenSubKey(StartupRegistration.RunKeyPath);
        return string.Equals(key?.GetValue(StartupRegistration.FileSearchValueName) as string,
            StartupRegistration.BuildTrayStartupCommand(GuiPath), StringComparison.OrdinalIgnoreCase);
    }

    public async Task SetFileSearchStartupAsync(bool enabled)
    {
        if (IsPackaged)
        {
            var task = await StartupTask.GetAsync(StartupRegistration.FileSearchTaskId);
            if (enabled && task.State == StartupTaskState.Disabled)
                await task.RequestEnableAsync();
            else if (!enabled && task.State == StartupTaskState.Enabled)
                task.Disable();
            var active = task.State is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy;
            if (active != enabled)
                throw new InvalidOperationException(task.State == StartupTaskState.DisabledByUser
                    ? "Enable FileSearch in Windows Settings → Apps → Startup."
                    : "Windows prevented the change to FileSearch startup.");
            return;
        }

        if (enabled)
        {
            if (!File.Exists(GuiPath))
                throw new InvalidOperationException("Could not locate FileSearch.Gui.exe.");
            using var key = Registry.CurrentUser.CreateSubKey(StartupRegistration.RunKeyPath);
            key.SetValue(StartupRegistration.FileSearchValueName,
                StartupRegistration.BuildTrayStartupCommand(GuiPath), RegistryValueKind.String);
        }
        else
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupRegistration.RunKeyPath, writable: true);
            key?.DeleteValue(StartupRegistration.FileSearchValueName, throwOnMissingValue: false);
        }
    }

    public bool IsBackgroundStartupEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupRegistration.RunKeyPath, writable: false);
            var command = key?.GetValue(StartupRegistration.ValueName) as string;
            return StartupRegistration.IsExpectedBackgroundStartupCommand(command, GetExecutablePath());
        }
        catch
        {
            return false;
        }
    }

    public void EnableBackgroundStartup()
    {
        using var key = Registry.CurrentUser.CreateSubKey(StartupRegistration.RunKeyPath);
        if (key is null)
            throw new InvalidOperationException($"Could not create registry key: {StartupRegistration.RunKeyPath}");

        key.SetValue(
            StartupRegistration.ValueName,
            StartupRegistration.BuildBackgroundStartupCommand(GetExecutablePath()),
            RegistryValueKind.String);
    }

    public void DisableBackgroundStartup()
    {
        using var key = Registry.CurrentUser.OpenSubKey(StartupRegistration.RunKeyPath, writable: true);
        key?.DeleteValue(StartupRegistration.ValueName, throwOnMissingValue: false);
    }

    private string GetExecutablePath()
    {
        var executablePath = _executablePathResolver();
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
            throw new InvalidOperationException("Could not resolve the FileSearch background indexer executable path.");

        return executablePath;
    }
}

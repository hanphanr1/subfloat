namespace SubFloat.App.Hosting;

/// <summary>The running app as seen by features (tray, main window): activation from another launch, and exit.</summary>
public interface IAppShell
{
    /// <summary>Raised on the UI thread when another launch asked this instance to come forward.</summary>
    event EventHandler? ActivationRequested;

    /// <summary>Ends the app from any thread. Hosted services are stopped and the container disposed afterwards.</summary>
    void RequestExit(int exitCode = ShellExitCodes.Ok);
}

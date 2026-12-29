using SpotifyLyricsWallpaper.Services;

namespace SpotifyLyricsWallpaper;

internal static class Program
{
    private static Mutex? _singleInstanceMutex;

    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length >= 2 && args[0] == "--watchdog" && int.TryParse(args[1], out int parentPid))
        {
            DesktopWallpaperHost.RunWatchdogLoop(parentPid);
            return;
        }

        _singleInstanceMutex = new Mutex(true, "SpotifyLyricsWallpaper_SingleInstance_Mutex", out bool createdNew);
        if (!createdNew)
        {
            return;
        }

        AppDomain.CurrentDomain.UnhandledException += (_, _) =>
        {
            DesktopWallpaperHost.RestoreDesktopWallpaper();
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            DesktopWallpaperHost.RestoreDesktopWallpaper();
            DesktopWallpaperHost.StopDesktopWatchdog();
        };

        ApplicationConfiguration.Initialize();
        Application.ThreadException += (_, _) =>
        {
            DesktopWallpaperHost.RestoreDesktopWallpaper();
        };
        Application.Run(new TrayApplicationContext());
    }
}

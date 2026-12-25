using Avalonia;

namespace SpBot.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Contains(AlwaysOn.Argument))
        {
            AlwaysOn.RunAsync().GetAwaiter().GetResult();
            return;
        }

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception e)
        {
            // Kept beside the app: why it closed by itself.
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "crash.log"), e.ToString());
            throw;
        }
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}

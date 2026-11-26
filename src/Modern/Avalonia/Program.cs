using Avalonia;
using Reko.Modern.Avalonia;

try
{
    return BuildApp().StartWithClassicDesktopLifetime(args);
}
catch (Exception exception)
{
    Console.Error.WriteLine($"Reko Avalonia frontend failed: {exception}");
    return 1;
}

static AppBuilder BuildApp() => AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();

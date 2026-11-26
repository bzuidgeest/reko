using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reko.Modern.Client;
using Reko.Modern.Mcp;
using Reko.Modern.Protocol;

try
{
    var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(args);
    builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
    builder.Services.AddSingleton(new HostClient(ConnectionOptions.FromEnvironment()));
    builder.Services.AddMcpServer().WithStdioServerTransport().WithTools<DecompilerTools>();
    await builder.Build().RunAsync();
    return 0;
}
catch (Exception exception)
{
    Console.Error.WriteLine($"Reko MCP adapter failed: {exception}");
    return 1;
}

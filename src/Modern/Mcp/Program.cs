using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reko.Modern.Client;
using Reko.Modern.Mcp;

try
{
    var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(args);
    builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
    var client = await SharedHost.ConnectAsync();
    var projects = new SharedProjects(client);
    builder.Services.AddSingleton(client);
    builder.Services.AddSingleton(projects);
    builder.Services.AddMcpServer().WithStdioServerTransport().WithTools<DecompilerTools>().WithTools(projects);
    await builder.Build().RunAsync();
    return 0;
}
catch (Exception exception)
{
    Console.Error.WriteLine($"Reko MCP adapter failed: {exception}");
    return 1;
}

using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Reko.Modern.Client;
using Reko.Modern.Protocol;

namespace Reko.Modern.Mcp;

public sealed record ProjectChoices(HostInfo Host, Guid? SelectedSessionId, SessionInfo[] Projects);

// This singleton belongs to one stdio adapter. Selection never changes another client's target.
[McpServerToolType]
public sealed class SharedProjects(HostClient client)
{
    private SessionInfo? selected;

    [McpServerTool(Name = "reko_discover_projects", ReadOnly = true),
     Description("Discover the connected Reko host and shared projects. Present existing projects or offer to open a new file in conversation. Never ask on stdin.")]
    public async Task<ProjectChoices> Discover(CancellationToken cancellationToken)
    {
        try
        {
            var host = await client.GetHostInfoAsync(cancellationToken);
            var state = await client.GetStateAsync(cancellationToken);
            if (host.InstanceId != state.InstanceId)
                throw new McpException("The host changed during discovery. Request the project list again.");
            var projects = state.Sessions.Select(s => s.Session).ToArray();
            var current = Volatile.Read(ref selected);
            return new(host, projects.FirstOrDefault(p => p.Id == current?.Id)?.Id, projects);
        }
        catch (HostException ex) when (ex.Code is "HostUnavailable" or "HostStopping")
        {
            throw new McpException("The shared host is unavailable. Start the GUI or shared host and request the project list again.", ex);
        }
    }

    [McpServerTool(Name = "reko_select_session"),
     Description("Select an open project. Use reko_save_project first for a legacy session with no projectPath. Returns its current session, programs and revision. Use the returned ID explicitly for subsequent session tools.")]
    public async Task<SessionInfo> Select(Guid sessionId, CancellationToken cancellationToken)
    {
        var session = await client.GetSessionAsync(sessionId, cancellationToken);
        if (session.ProjectPath is null)
            throw new McpException("Save this legacy session with reko_save_project and an absolute .dcproject path before selecting it.");
        return Remember(session);
    }

    internal SessionInfo Remember(SessionInfo session)
    {
        Volatile.Write(ref selected, session);
        return session;
    }

    [McpServerTool(Name = "reko_shutdown_host", Destructive = true),
     Description("Only on explicit user request, stop the shared host for ALL clients and interrupt active jobs. Pass the current host instance ID from discovery. Persisted projects survive shutdown.")]
    public Task<bool> Shutdown(Guid instanceId, CancellationToken cancellationToken) =>
        client.ShutdownAsync(instanceId, cancellationToken);
}

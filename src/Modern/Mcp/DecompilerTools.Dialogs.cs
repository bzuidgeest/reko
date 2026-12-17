using System.ComponentModel;
using ModelContextProtocol.Server;
using Reko.Modern.Protocol;

namespace Reko.Modern.Mcp;

public sealed partial class DecompilerTools
{
    [McpServerTool(Name = "reko_host_info"), Description("Read the connected host's instance ID, protocol and engine version and engine directory.")]
    public Task<HostInfo> HostInfo(CancellationToken cancellationToken) =>
        client.GetHostInfoAsync(cancellationToken);

    [McpServerTool(Name = "reko_open_or_browse"), Description("Open an absolute host path. An archive returns entries without creating a session. Choose a file by appending its fragment verbatim to fragments and repeat with the same path for nested archives. Supply an unused absolute .dcproject projectPath for the selected binary or accept the host default.")]
    public async Task<OpenResult> OpenOrBrowse(string path, string[]? fragments = null, CancellationToken cancellationToken = default, string? projectPath = null)
    {
        var result = await client.OpenOrBrowseAsync(new(path, Fragments: fragments, ProjectPath: projectPath, ReuseProject: true), cancellationToken);
        if (result.Session is { } session) projects.Remember(session);
        return result;
    }

    [McpServerTool(Name = "reko_list_assemblers"), Description("List available assembler architecture identifiers for reko_open_assembler.")]
    public Task<AssemblerCatalog> ListAssemblers(CancellationToken cancellationToken) =>
        client.GetAssemblersAsync(cancellationToken);

    [McpServerTool(Name = "reko_open_assembler"), Description("Assemble a source file at an absolute host path into a new project. Supply an unused absolute .dcproject projectPath or accept the host default. Optionally specify an architecture-specific load address.")]
    public async Task<SessionInfo> OpenAssembler(string path, string architecture, string? loadAddress = null,
        CancellationToken cancellationToken = default, string? projectPath = null) =>
        projects.Remember(await client.OpenAssemblerAsync(path, architecture, loadAddress, cancellationToken, projectPath));

    [McpServerTool(Name = "reko_check_type"), Description("Validate and preview a Hungarian type such as i32, pch or ab without editing. Apply with reko_mark_type or reko_mark_types.")]
    public Task<DeclarationCheck> CheckType(string type, CancellationToken cancellationToken) =>
        client.CheckTypeAsync(type, cancellationToken);

    [McpServerTool(Name = "reko_preview_structure"), Description("Render a structure draft in offset order. Supply fields with offset (decimal or 0x hex string), dataType, name and description. Resubmit changed fields to revise the preview. It does not define a project type.")]
    public Task<StructurePreview> PreviewStructure(string name, StructureField[] fields, CancellationToken cancellationToken) =>
        client.PreviewStructureAsync(new(name, fields), cancellationToken);

    [McpServerTool(Name = "reko_check_declaration"), Description("Validate a procedure name, C signature or global declaration at an address before applying it with reko_set_declaration.")]
    public Task<DeclarationCheck> CheckDeclaration(Guid sessionId, Guid programId, string address, string text,
        CancellationToken cancellationToken) =>
        client.CheckDeclarationAsync(new(sessionId, programId, address, text), cancellationToken);

    [McpServerTool(Name = "reko_check_signature"), Description("Check a procedure C signature against the program's platform without applying it.")]
    public Task<SignatureCheck> CheckSignature(Guid sessionId, Guid programId, string signature, CancellationToken cancellationToken) =>
        client.CheckSignatureAsync(new(sessionId, programId, signature), cancellationToken);

    [McpServerTool(Name = "reko_list_segments"), Description("Read segment names, addresses, lengths, access flags, address-unit sizes and procedure and global counts. Segment layout is read-only.")]
    public Task<SegmentInfo[]> ListSegments(Guid sessionId, Guid programId, CancellationToken cancellationToken) =>
        client.GetSegmentsAsync(new(sessionId, programId), cancellationToken);

    [McpServerTool(Name = "reko_list_segment_procedures"), Description("Read procedures in a segment by its start address. Use up to 200 per page.")]
    public Task<ProcedurePage> ListSegmentProcedures(Guid sessionId, Guid programId, string segmentAddress,
        int offset = 0, int count = 200, long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        client.GetSegmentProceduresAsync(new(sessionId, programId, segmentAddress, offset, count, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_list_globals"), Description("Read typed globals in a segment by its start address, including names, types, sizes and values. Use up to 200 per page.")]
    public Task<GlobalsPage> ListGlobals(Guid sessionId, Guid programId, string segmentAddress,
        int offset = 0, int count = 200, long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        client.GetGlobalsAsync(new(sessionId, programId, segmentAddress, offset, count, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_list_symbol_sources"), Description("List configured symbol sources and installed host assemblies. Configured sources may be placeholders. Inspect an assembly with reko_list_symbol_classes.")]
    public Task<SymbolCatalog> ListSymbolSources(CancellationToken cancellationToken) =>
        client.GetSymbolSourcesAsync(cancellationToken);

    [McpServerTool(Name = "reko_list_symbol_classes"), Description("Find compatible symbol source classes in an assembly filename returned by reko_list_symbol_sources.")]
    public Task<SymbolProvider[]> ListSymbolClasses(string assembly, CancellationToken cancellationToken) =>
        client.GetSymbolClassesAsync(new(assembly), cancellationToken);

    [McpServerTool(Name = "reko_load_symbols"), Description("Read symbols from an absolute host path for display. Omit provider for automatic detection or pass a provider object returned by reko_list_symbol_sources or reko_list_symbol_classes. Returns up to 10,000 symbols and the total. Analysis is unchanged.")]
    public Task<SymbolList> LoadSymbols(Guid sessionId, Guid programId, string path, SymbolProvider? provider = null,
        CancellationToken cancellationToken = default) =>
        client.LoadSymbolsAsync(new(sessionId, programId, path, provider), cancellationToken);

    [McpServerTool(Name = "reko_set_program_properties"), Description("Replace program settings before analysis. Read reko_program_properties first and pass through unchanged values. Heuristics are IDs. Optional processorOptions and platformOptions map setting names to listed choice values. Omit a map to preserve existing settings on the same platform. assemblyOutput controls addresses, bytes and canonical rendering in generated assembly. The on-load script can execute on the host. Requires the current revision.")]
    public Task<SessionInfo> SetProgramProperties(Guid sessionId, Guid programId, string platform, string? outputFilePolicy,
        string[] heuristics, bool onLoadScriptEnabled, string? onLoadScript, long expectedRevision, CancellationToken cancellationToken,
        Dictionary<string, string>? processorOptions = null, Dictionary<string, string>? platformOptions = null,
        AssemblyOutputOptions? assemblyOutput = null) =>
        client.SetProgramPropertiesAsync(new(sessionId, programId, platform, outputFilePolicy, heuristics, onLoadScriptEnabled,
            onLoadScript, expectedRevision, processorOptions, platformOptions, assemblyOutput), cancellationToken);

    [McpServerTool(Name = "reko_get_procedure_settings"), Description("Read a scanned procedure's editable name, signature, flags, varargs parser, debug tracing and revision before reko_edit_procedure.")]
    public Task<ProcedureUser> GetProcedureSettings(Guid sessionId, Guid procedureId, CancellationToken cancellationToken) =>
        client.GetProcedureUserAsync(new(sessionId, procedureId), cancellationToken);

    [McpServerTool(Name = "reko_set_debug_trace"), Description("Enable or disable debug tracing for a scanned procedure. Requires the current revision.")]
    public Task<SessionInfo> SetDebugTrace(Guid sessionId, Guid procedureId, bool enabled, long expectedRevision,
        CancellationToken cancellationToken) =>
        client.SetDebugTraceAsync(new(sessionId, procedureId, enabled, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_get_register_values"), Description("Read register assumptions, available registers and revision for a scanned procedure.")]
    public Task<RegisterValues> GetRegisterValues(Guid sessionId, Guid procedureId, CancellationToken cancellationToken) =>
        client.GetRegisterValuesAsync(new(sessionId, procedureId), cancellationToken);

    [McpServerTool(Name = "reko_set_register_values"), Description("Replace procedure register assumptions with register/value pairs (hexadecimal or *). An empty array clears them. Requires the current revision.")]
    public Task<SessionInfo> SetRegisterValues(Guid sessionId, Guid procedureId, RegisterValue[] values, long expectedRevision,
        CancellationToken cancellationToken) =>
        client.SetRegisterValuesAsync(new(sessionId, procedureId, values, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_get_instruction_register_values"), Description("Read register assumptions, available registers and revision for an instruction address.")]
    public Task<InstructionRegisterValues> GetInstructionRegisterValues(Guid sessionId, Guid programId, string address,
        CancellationToken cancellationToken) =>
        client.GetInstructionRegisterValuesAsync(new(sessionId, programId, address), cancellationToken);

    [McpServerTool(Name = "reko_set_instruction_register_values"), Description("Replace register/value pairs (hexadecimal or *) at one instruction. An empty array clears them. Requires the current revision.")]
    public Task<SessionInfo> SetInstructionRegisterValues(Guid sessionId, Guid programId, string address, RegisterValue[] values,
        long expectedRevision, CancellationToken cancellationToken) =>
        client.SetInstructionRegisterValuesAsync(new(sessionId, programId, address, values, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_get_jump_table"), Description("Read an indirect jump's table, available index registers, pointer size and session revision.")]
    public Task<JumpTableInfo> GetJumpTable(Guid sessionId, Guid programId, string address, CancellationToken cancellationToken) =>
        client.GetJumpTableAsync(new(sessionId, programId, address), cancellationToken);

    [McpServerTool(Name = "reko_preview_jump_table"), Description("Decode 1 to 1024 entries without editing. Entry size is in bytes. Supply relativeBase for signed offsets, otherwise read architecture code pointers. Returns ordered destinations with their first instructions.")]
    public Task<JumpTableEntry[]> PreviewJumpTable(Guid sessionId, Guid programId, string address, string tableAddress,
        int entrySize, int count, long expectedRevision, CancellationToken cancellationToken, string? relativeBase = null) =>
        client.PreviewJumpTableAsync(new(sessionId, programId, address, tableAddress, entrySize, count, relativeBase, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_set_jump_table"), Description("Set an indirect jump's table address, index register, entry size in bytes and ordered destination addresses (duplicates allowed). Pass null to remove. Restart analysis to rescan an already scanned jump.")]
    public Task<SessionInfo> SetJumpTable(Guid sessionId, Guid programId, string address, JumpTableDefinition? table,
        long expectedRevision, CancellationToken cancellationToken) =>
        client.SetJumpTableAsync(new(sessionId, programId, address, table, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_get_call_site"), Description("Check whether an instruction is a call and read its no-return flag and revision.")]
    public Task<CallSiteInfo> GetCallSite(Guid sessionId, Guid programId, string address, CancellationToken cancellationToken) =>
        client.GetCallSiteAsync(new(sessionId, programId, address), cancellationToken);

    [McpServerTool(Name = "reko_set_call_site"), Description("Set or clear the no-return flag at a call instruction. Requires the current revision.")]
    public Task<SessionInfo> SetCallSite(Guid sessionId, Guid programId, string address, bool noReturn, long expectedRevision,
        CancellationToken cancellationToken) =>
        client.SetCallSiteAsync(new(sessionId, programId, address, noReturn, expectedRevision), cancellationToken);

    [McpServerTool(Name = "reko_list_text_encodings"), Description("List text encodings available on the host. Read the current program encoding with reko_program_properties.")]
    public Task<TextEncodingInfo[]> ListTextEncodings(CancellationToken cancellationToken) =>
        client.GetTextEncodingsAsync(cancellationToken);

    [McpServerTool(Name = "reko_set_text_encoding"), Description("Change the shared program text encoding by name or pass null to restore the default. Requires the current revision.")]
    public Task<SessionInfo> SetTextEncoding(Guid sessionId, Guid programId, string? encoding, long expectedRevision,
        CancellationToken cancellationToken) =>
        client.SetTextEncodingAsync(new(sessionId, programId, encoding, expectedRevision), cancellationToken);
}

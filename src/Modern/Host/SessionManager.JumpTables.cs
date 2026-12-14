using Reko.Core;
using Reko.Core.Collections;
using Reko.Modern.Protocol;

namespace Reko.Modern.Host;

public sealed partial class SessionManager
{
    private static Address IndirectJumpAddress(Reko.Core.Program program, string text)
    {
        var address = ParseMappedAddress(program, text);
        StoredBytes(program, address);
        var instruction = program.CreateDisassembler(program.Architecture, address).FirstOrDefault();
        if (instruction?.InstructionClass.HasFlag(InstrClass.JumpInd) != true)
            throw new RequestException("InvalidJump", "Select an indirect jump instruction.");
        return address;
    }

    public Task<JumpTableInfo> GetJumpTableAsync(AddressRequest request) => OnEngine(() =>
    {
        var session = FindSession(request.SessionId);
        var program = FindProgram(session, EnsureCurrentStage(session), request.ProgramId);
        var address = IndirectJumpAddress(program, request.Address);
        var pointerSize = (int) program.Platform.PointerType.Size;
        JumpTableDefinition? definition = null;
        if (program.User.IndirectJumps.TryGetValue(address, out var jump) && jump.Table is { } table)
        {
            var size = table.Size > 0 && table.Addresses.Count > 0 ? (int) table.Size / table.Addresses.Count : pointerSize;
            definition = new(table.Address.ToString(), jump.IndexRegister!.Name, size,
                table.Addresses.Select(a => a.ToString()).ToArray());
        }
        var registers = program.Architecture.GetRegisters().Select(r => r.Name).Distinct().Order(StringComparer.Ordinal).ToArray();
        lock (gate) return new JumpTableInfo(address.ToString(), pointerSize, registers, definition, session.Info.Revision);
    });

    private static Address TableAddress(Reko.Core.Program program, string text, int size, int count)
    {
        if (size is not (1 or 2 or 4 or 8) || count is < 1 or > 1024)
            throw new RequestException("InvalidTable", "Specify 1 to 1024 entries of 1, 2, 4 or 8 bytes.");
        var address = ParseMappedAddress(program, text);
        if (StoredBytes(program, address).Remaining < (ulong) (size * count))
            throw new RequestException("InvalidTable", "The table extends past the stored bytes in its segment.");
        return address;
    }

    public Task<JumpTableEntry[]> PreviewJumpTableAsync(PreviewJumpTableRequest request) => OnEngine(() =>
    {
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        var program = FindProgram(session, EnsureCurrentStage(session), request.ProgramId);
        var address = IndirectJumpAddress(program, request.Address);
        var size = request.EntrySize;
        var table = TableAddress(program, request.TableAddress, size, request.Count);
        var arch = program.Architecture;
        if (!program.TryCreateImageReader(arch, table, size * request.Count, out var reader))
            throw new RequestException("InvalidTable", "Cannot read the table.");
        var state = arch.CreateProcessorState();
        state.InstructionPointer = address;
        Address? origin = string.IsNullOrWhiteSpace(request.RelativeBase) ? null : ParseAddress(program, request.RelativeBase);
        var entries = new JumpTableEntry[request.Count];
        for (int i = 0; i < entries.Length; i++)
        {
            var start = reader.Offset;
            var target = origin is { } basis
                ? basis + (size switch
                {
                    1 => (sbyte) reader.ReadByte(),
                    2 => reader.ReadInt16(),
                    4 => reader.ReadInt32(),
                    _ => reader.ReadInt64()
                })
                : arch.ReadCodeAddress(size, reader, state);
            if (target is not { } destination || reader.Offset - start != size)
                throw new RequestException("InvalidTable", $"Cannot read a {size}-byte code address at entry {i}.");
            StoredBytes(program, destination);
            var first = program.CreateDisassembler(arch, destination).FirstOrDefault();
            entries[i] = new(destination.ToString(), first?.ToString() ?? "");
        }
        return entries;
    });

    public Task<SessionInfo> SetJumpTableAsync(SetJumpTableRequest request) => OnEngine(() =>
    {
        var session = FindSession(request.SessionId);
        lock (gate) CheckRevision(session, request.ExpectedRevision);
        RequireIdle(session);
        var engine = EnsureCurrentStage(session);
        var program = FindProgram(session, engine, request.ProgramId);
        var address = IndirectJumpAddress(program, request.Address);
        var edit = new StagedEdit(session.Info.AnalysisStage, "jumpTable", request.ProgramId, address.ToString(), JumpTable: request.Table);
        return CommitStagedEdit(session, edit, "JumpTableChanged", () => ApplyEdit(session, program, engine, edit));
    });

    private static void ApplyJumpTable(Reko.Core.Program program, Address address, JumpTableDefinition? definition)
    {
        var jumps = program.User.IndirectJumps;
        var tables = program.User.JumpTables;
        bool Shared(Address key) => jumps.Any(pair => pair.Key != address && pair.Value.Table?.Address == key);
        UserIndirectJump? replacement = null;
        if (definition is { } input)
        {
            var key = TableAddress(program, input.TableAddress, input.EntrySize, input.Destinations?.Length ?? 0);
            var register = string.IsNullOrWhiteSpace(input.IndexRegister) ? null : program.Architecture.GetRegister(input.IndexRegister);
            if (register is null)
                throw new RequestException("InvalidRegister", "Choose an index register for this architecture.");
            var targets = input.Destinations!.Select(text => ParseMappedAddress(program, text)).ToArray();
            foreach (var target in targets) StoredBytes(program, target);
            var size = targets.Length * input.EntrySize;
            ImageMapVectorTable table;
            if (tables.TryGetValue(key, out var existing) && Shared(key))
            {
                if (existing.Size != size || !existing.Addresses.SequenceEqual(targets))
                    throw new RequestException("TableConflict", "Another jump uses a different table at this address.");
                table = existing;
            }
            else
                table = new ImageMapVectorTable(key, targets, size);
            replacement = new UserIndirectJump { Address = address, IndexRegister = register, Table = table };
        }
        if (jumps.TryGetValue(address, out var previous) && previous.Table is { } old && !Shared(old.Address))
            tables.Remove(old.Address);
        if (replacement is null)
            jumps.Remove(address);
        else
        {
            tables[replacement.Table!.Address] = replacement.Table;
            jumps[address] = replacement;
        }
    }
}

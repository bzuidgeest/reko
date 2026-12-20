using NUnit.Framework;
using Reko.Modern.Host;
using Reko.Modern.Protocol;

namespace Reko.Modern.Tests;

public sealed partial class HostWorkflowTests
{
    private string BatchInput()
    {
        var path = Path.Combine(directory, $"batch-{Guid.NewGuid():N}.elf");
        // A caller and a leaf, so renaming the leaf also changes the caller's source.
        WriteElf(path, [0xE8, 1, 0, 0, 0, 0xC3, 0x55, 0x48, 0x89, 0xE5, 0x31, 0xC0, 0x5D, 0xC3]);
        return path;
    }

    [Test]
    public Task McpBatchEditsPublishOneRevisionAndRefreshCallers() => WithSharedHost(async (host, token) =>
    {
        var gui = await host.ConnectOrStartAsync(token);
        await using var adapter = await StartAdapter(token);
        var session = await gui.OpenBinaryAsync(BatchInput(), token);
        var job = await gui.DecompileAsync(session.Id, token);
        Assert.That((await gui.WaitForJobAsync(job.Id, token)).State, Is.EqualTo(JobState.Completed));
        var page = await gui.GetProceduresAsync(session.Id, token: token);
        var procedures = page.Items.OrderBy(p => p.Address).ToArray();
        Assert.That(procedures.Length, Is.EqualTo(2));
        var caller = procedures[0];
        var leaf = procedures[1];
        var cursor = await gui.GetStateAsync(token);
        var updated = await Call<SessionInfo>(adapter, "reko_rename_procedures", token, new()
        {
            ["sessionId"] = session.Id, ["expectedRevision"] = page.Revision,
            ["renames"] = new[] { new { procedureId = caller.Id, name = "caller" }, new { procedureId = leaf.Id, name = "leaf" } }
        });
        Assert.That(updated.Revision, Is.EqualTo(page.Revision + 1));
        var changes = await gui.GetChangesAsync(new(cursor.InstanceId, cursor.Sequence, WaitMilliseconds: 0), token);
        Assert.That(changes.Changes, Has.Count.EqualTo(1));
        var sources = await Call<ProcedureDetail[]>(adapter, "reko_get_procedures", token, new()
        {
            ["sessionId"] = session.Id, ["procedureIds"] = new[] { leaf.Id, caller.Id }, ["expectedRevision"] = updated.Revision
        });
        Assert.That(sources.Select(s => s.Procedure.Name), Is.EqualTo(new[] { "leaf", "caller" }));
        Assert.That(sources[1].Source.Text, Does.Contain("leaf("));
        Assert.That(sources.All(s => s.Source.Revision == updated.Revision), Is.True);
        Assert.That((await gui.GetProceduresAsync(session.Id, token: token)).Items.Select(p => p.Name),
            Is.EquivalentTo(new[] { "caller", "leaf" }));
        var edited = await Call<SessionInfo>(adapter, "reko_edit_procedures", token, new()
        {
            ["sessionId"] = session.Id, ["expectedRevision"] = updated.Revision,
            ["edits"] = new object[] { new { procedureId = caller.Id, name = "dispatch" },
                new { procedureId = leaf.Id, name = "answer", signature = "int answer(void)" } }
        });
        Assert.That(edited.Revision, Is.EqualTo(updated.Revision + 1));
        Assert.That((await gui.GetProcedureAsync(new(session.Id, leaf.Id), token)).Procedure.Signature, Is.EqualTo("int answer(void)"));
        var comments = await Call<SessionInfo>(adapter, "reko_set_comments", token, new()
        {
            ["sessionId"] = session.Id, ["expectedRevision"] = edited.Revision, ["programId"] = caller.ProgramId,
            ["comments"] = new[] { new { address = caller.Address, text = "entry" }, new { address = leaf.Address, text = "return" } }
        });
        Assert.That(comments.Revision, Is.EqualTo(edited.Revision + 1));
        Assert.That((await gui.GetCommentAsync(new(session.Id, caller.ProgramId, leaf.Address), token)).Text, Is.EqualTo("return"));
        var declarations = await Call<SessionInfo>(adapter, "reko_set_declarations", token, new()
        {
            ["sessionId"] = session.Id, ["expectedRevision"] = comments.Revision, ["programId"] = caller.ProgramId,
            ["declarations"] = new[] { new { address = caller.Address, text = "dispatch_entry" }, new { address = leaf.Address, text = "int get_answer(void)" } }
        });
        Assert.That(declarations.Revision, Is.EqualTo(comments.Revision + 1));
        Assert.That((await gui.GetProcedureAsync(new(session.Id, caller.Id), token)).Source.Text, Does.Contain("get_answer("));
    });

    [Test]
    public async Task BatchValidationSwapsAndReplay()
    {
        var store = Path.Combine(directory, $"batch-store-{Guid.NewGuid():N}");
        SessionInfo session;
        ProcedureInfo a, b;
        await using (var first = new SessionManager(runtime!, store))
        {
            session = await first.OpenAsync(BatchInput());
            Assert.That((await WaitAsync(first, first.Start(session.Id))).State, Is.EqualTo(JobState.Completed));
            session = first.GetSession(session.Id);
            var ids = first.GetProcedures(new(session.Id)).Items;
            (a, b) = (ids[0], ids[1]);
            Task<SessionInfo> Edit(params ProcedureBatchEdit[] edits) =>
                first.EditProceduresAsync(new(session.Id, edits, session.Revision));
            var original = first.ListOutputs(session.Id).Select(o => first.GetOutput(new(session.Id, o.Id))).ToArray();
            Assert.That(Assert.ThrowsAsync<RequestException>(() => Edit(new(a.Id, "first"), new(b.Id, "return")))!.Code, Is.EqualTo("InvalidName"));
            Assert.That(Assert.ThrowsAsync<RequestException>(() => Edit(new(a.Id, "first"), new(a.Id, "second")))!.Code, Is.EqualTo("DuplicateTarget"));
            Assert.That(Assert.ThrowsAsync<RequestException>(() => Edit(new(a.Id, "first"), new(b.Id, "first")))!.Code, Is.EqualTo("DuplicateName"));
            Assert.That(Assert.ThrowsAsync<RequestException>(() => Edit(new(a.Id, "first"), new(Guid.NewGuid(), "other")))!.Code, Is.EqualTo("UnknownProcedure"));
            Assert.That(Assert.ThrowsAsync<RequestException>(() => Edit(new(a.Id, "first"), new(b.Id, Signature: "!!!")))!.Code, Is.EqualTo("InvalidSignature"));
            Assert.That(Assert.ThrowsAsync<RequestException>(() => first.SetCommentsAsync(new(session.Id, a.ProgramId,
                [new(a.Address, "first"), new("bad-address", "second")], session.Revision)))!.Code, Is.EqualTo("InvalidAddress"));
            Assert.That((await first.GetCommentAsync(new(session.Id, a.ProgramId, a.Address))).Text, Is.Null);
            Assert.That(Assert.ThrowsAsync<RequestException>(() => first.SetDeclarationsAsync(new(session.Id, a.ProgramId,
                [new(a.Address, "first"), new(b.Address, "!!!")], session.Revision)))!.Code, Is.EqualTo("InvalidDeclaration"));
            Assert.That(first.ListOutputs(session.Id).Select(o => first.GetOutput(new(session.Id, o.Id))), Is.EqualTo(original));
            Assert.That((await first.GetProcedureAsync(new(session.Id, a.Id))).Procedure.Name, Is.EqualTo(a.Name));
            var renamed = await Edit(new(a.Id, "alpha"), new(b.Id, "beta"));
            Assert.That(renamed.Revision, Is.EqualTo(session.Revision + 1));
            Assert.That(Assert.ThrowsAsync<RequestException>(() => Edit(new(a.Id, "other"), new(b.Id, "stale")))!.Code, Is.EqualTo("StaleRevision"));
            session = renamed;
            Assert.That((await Edit(new(a.Id, "alpha"), new(b.Id, "beta"))).Revision, Is.EqualTo(renamed.Revision));
            session = await Edit(new(a.Id, "beta"), new(b.Id, "alpha", "int alpha(void)"));
            Assert.That(session.Revision, Is.EqualTo(renamed.Revision + 1));
        }
        await using var restored = new SessionManager(runtime!, store);
        var result = await restored.GetProcedureSourcesAsync(new(session.Id, [a.Id, b.Id], 16, session.Revision));
        Assert.That(result.Select(p => p.Procedure.Name), Is.EqualTo(new[] { "beta", "alpha" }));
        Assert.That(result[1].Procedure.Signature, Is.EqualTo("int alpha(void)"));
        Assert.That(result.All(p => p.Source.NextOffset == 16), Is.True);
        Assert.That((await restored.GetProcedureAsync(new(session.Id, b.Id))).Source.Text, Does.Contain("alpha("));
    }
}

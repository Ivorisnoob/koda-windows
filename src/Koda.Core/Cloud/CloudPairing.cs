using System.Globalization;
using System.Text.Json.Nodes;

namespace Koda.Core.Cloud;

public sealed partial class CloudAccount
{
    /// <summary>Existing device: display the code and compare the digits before adding a device.</summary>
    public Task AddDeviceAsync(Action<string, string> showCode, Func<string, CancellationToken, Task<bool>> confirm,
        CancellationToken ct = default) => PairAsync(null, null, true, showCode, confirm, ct);

    /// <summary>New device: join from a typed code or a previously scanned/copy-pasted pairing link.</summary>
    public Task JoinAsync(string server, string codeOrLink, Func<string, CancellationToken, Task<bool>> confirm,
        CancellationToken ct = default) => PairAsync(server, codeOrLink, false, null, confirm, ct);

    private Task PairAsync(string? server, string? codeOrLink, bool existing, Action<string, string>? showCode,
        Func<string, CancellationToken, Task<bool>> confirm, CancellationToken ct) => Serial(async () =>
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        var cancel = deadline.Token;
        Uri origin;
        ulong? handle = null, joinedAccount = null;
        var mailbox = "";
        var installed = false;
        var mailboxToken = "";
        var finished = false;
        string? scanned = null;
        if (existing) origin = Server;
        else
        {
            EnsureDisconnected();
            if (codeOrLink!.Contains("://", StringComparison.Ordinal))
            {
                var link = Call("mailbox.read_link", new() { ["link"] = codeOrLink.Trim() });
                scanned = Need(link, "mailbox_id");
                server = Need(link, "origin");
            }
            origin = ParseOrigin(server!);
        }

        JsonObject Args() => new() { ["pair"] = handle, ["now_ms"] = Now };
        string MailboxPath() => "/v1/pairing/" + Uri.EscapeDataString(mailbox);
        async Task HandleOutputs(JsonObject answer)
        {
            foreach (var node in answer["outputs"]?.AsArray() ?? new JsonArray())
            {
                var output = node!.AsObject();
                switch (Str(output, "type"))
                {
                    case "post":
                        var post = Call("mailbox.post", new() { ["seq"] = output["seq"]?.DeepClone(), ["message"] = Need(output, "body") });
                        await Send(HttpMethod.Put, MailboxPath() + "/messages", cancel, Body(post), mailboxToken, origin);
                        break;
                    case "digits":
                        if (!await Outside(() => confirm(Need(output, "digits"), cancel)))
                            throw new CloudException("pair_cancelled", "The digits weren't confirmed. Pairing stopped.");
                        await HandleOutputs(Call("pair.confirm", Args()));
                        break;
                    case "append":
                        var token = await Session(cancel);
                        try { await Send(HttpMethod.Post, "/v1/chain", cancel, Body(output), token); }
                        catch (CloudException e) when (e.Code == "chain_conflict")
                        {
                            Call("pair.append_refused", Args()); throw;
                        }
                        var next = Call("pair.appended", Args());
                        Save();
                        await HandleOutputs(next);
                        break;
                    case "fetch_chain":
                        var request = Args(); request["account_id"] = Need(output, "account_id");
                        joinedAccount = Id(Call("pair.account", request), "account");
                        await FetchChain(await Session(cancel, joinedAccount, origin), cancel, joinedAccount, origin);
                        await HandleOutputs(Call("pair.chain_fetched", Args()));
                        break;
                    case "install":
                        if (joinedAccount is null) throw new CloudException("protocol", "Pairing did not return a device.");
                        Adopt(joinedAccount.Value, origin);
                        installed = true;
                        await HandleOutputs(Call("pair.installed", Args()));
                        finished = true;
                        break;
                    case "done":
                        finished = true;
                        break;
                }
            }
        }

        try
        {
            if (existing)
            {
                await FetchChain(await Session(cancel), cancel);
                var packet = await Send(HttpMethod.Post, "/v1/pairing", cancel);
                var opened = Call("mailbox.open_read", new() { ["body"] = B64(packet) });
                var mailboxId = Need(opened, "mailbox_id");
                mailbox = Need(opened, "mailbox_url");
                mailboxToken = Need(opened, "token");
                handle = Id(Account("pair.existing", new() { ["now_ms"] = Now, ["mailbox_id"] = mailboxId }), "pair");
                var link = Call("mailbox.link", new() { ["origin"] = origin.GetLeftPart(UriPartial.Authority), ["mailbox_id"] = mailboxId });
                showCode!(Need(opened, "code").ToUpperInvariant(), Need(link, "link"));
            }
            else
            {
                var code = string.Concat(codeOrLink!.ToLowerInvariant().Where(char.IsAsciiLetterOrDigit));
                var join = Call("mailbox.join", scanned is null ? new() { ["code"] = code } : new() { ["mailbox_id"] = scanned });
                mailboxToken = Need(join, "token");
                var packet = await Send(HttpMethod.Post, "/v1/pairing/join", cancel, Body(join), origin: origin);
                var joined = Call("mailbox.join_read", new() { ["body"] = B64(packet) });
                var mailboxId = Need(joined, "mailbox_id");
                if (scanned is not null && mailboxId != scanned)
                    throw new CloudException("pair_conflict", "The server joined a different pairing.");
                mailbox = Need(joined, "mailbox_url");
                var started = Call("pair.new", new() { ["now_ms"] = Now, ["mailbox_id"] = mailboxId, ["origin"] = origin.GetLeftPart(UriPartial.Authority) });
                handle = Id(started, "pair");
                await HandleOutputs(started);
            }

            ulong seen = 0;
            while (!finished)
            {
                cancel.ThrowIfCancellationRequested();
                var packet = await Send(HttpMethod.Get, MailboxPath() + "/messages?after=" + seen.ToString(CultureInfo.InvariantCulture),
                    cancel, token: mailboxToken, origin: origin);
                var page = Call("mailbox.messages_read", new() { ["body"] = B64(packet) });
                foreach (var node in page["messages"]?.AsArray() ?? new JsonArray())
                {
                    var message = node!.AsObject();
                    seen = Math.Max(seen, Id(message, "n"));
                    var request = Args(); request["body"] = Need(message, "body");
                    await HandleOutputs(Call("pair.receive", request));
                    if (finished) break;
                }
            }
            if (!existing)
            {
                // Pairing itself is complete; a temporary connection failure must not undo it.
                try
                {
                    await AppendLink("account.rename", new()
                    {
                        ["device_id"] = Need(Info(), "device_id"), ["name"] = DeviceName(Environment.MachineName), ["platform"] = "windows",
                    }, await Session(cancel), cancel);
                }
                catch (Exception e) when (e is CloudException or HttpRequestException or OperationCanceledException) { }
            }
            return true;
        }
        finally
        {
            if (handle is not null)
            {
                if (!finished) Call("pair.cancel", Args());
                Call("pair.close", Args());
            }
            if (joinedAccount is not null && _account != joinedAccount)
                Account("account.close", handle: joinedAccount);
            // The joining device must not delete the mailbox before the original device receives step 6.
            if (mailbox.Length > 0 && (existing || !installed))
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await Send(HttpMethod.Delete, MailboxPath(), cleanup.Token, token: mailboxToken, origin: origin); }
                catch (Exception e) when (e is CloudException or HttpRequestException or OperationCanceledException) { }
            }
        }
    }, ct);
}

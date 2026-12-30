using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using MailClient.Core.Models;
using MailClient.Mail.Imap;
using Xunit;

namespace MailClient.Infrastructure.Tests;

// Runs the real MailKit client against a scripted IMAP server on localhost.
public sealed class ImapAttachmentTests
{
    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.4 test file");
    private static readonly byte[] Logo = [0x89, 0x50, 0x4E, 0x47, 0x00, 0xFF];

    // HTML with an embedded logo, a PDF sent as inline (as Apple Mail does) and a regular one
    // with an encoded Japanese name.
    private const string Structure =
        "((\"text\" \"html\" (\"charset\" \"utf-8\") NIL NIL \"7bit\" 20 1 NIL NIL NIL NIL)" +
        "(\"image\" \"png\" (\"name\" \"logo.png\") \"<logo@x>\" NIL \"base64\" 100 NIL (\"inline\" (\"filename\" \"logo.png\")) NIL NIL)" +
        "(\"application\" \"octet-stream\" (\"name\" \"photo.jpg\") \"<photo@x>\" NIL \"base64\" 100 NIL (\"inline\" (\"filename\" \"photo.jpg\")) NIL NIL)" +
        " \"related\" (\"boundary\" \"r\") NIL NIL NIL)" +
        "(\"application\" \"pdf\" (\"name\" \"inline.pdf\") NIL NIL \"base64\" 24 NIL (\"inline\" (\"filename\" \"inline.pdf\")) NIL NIL)" +
        "(\"application\" \"pdf\" NIL NIL NIL \"base64\" 7800 NIL (\"attachment\" (\"filename*\" \"utf-8''%E8%AB%8B%E6%B1%82%E6%9B%B8.pdf\")) NIL NIL)";

    private static readonly string FullMessage = string.Join("\r\n",
        "MIME-Version: 1.0", "Content-Type: multipart/related; boundary=r", "",
        "--r", "Content-Type: text/html", "", "<p>hello</p><img src=\"cid:logo%40x\">",
        "--r", "Content-Type: image/png", "Content-ID: <logo@x>", "Content-Transfer-Encoding: base64", "", Convert.ToBase64String(Logo),
        "--r", "Content-Type: application/pdf", "Content-ID: <file@x>", "Content-Transfer-Encoding: base64", "", Convert.ToBase64String(Pdf),
        "--r--", "");

    [Fact]
    public async Task ListsPdfs_IncludingInlineOnes_ButNotEmbeddedImages()
    {
        using var server = new ScriptedImapServer("id@x");
        using var client = await server.ConnectAsync();

        var attachments = await client.FetchAttachmentListAsync("INBOX", Message("id@x"), default);

        Assert.Equal(["inline.pdf", "請求書.pdf"], attachments.Select(a => a.FileName));
        Assert.Equal(["2", "3"], attachments.Select(a => a.PartSpecifier));
        Assert.All(attachments, a => Assert.Equal("application/pdf", a.ContentType));
        Assert.Equal(5700, attachments[1].Size);
    }

    [Fact]
    public async Task Download_WritesTheDecodedFile()
    {
        using var server = new ScriptedImapServer("id@x");
        using var client = await server.ConnectAsync();
        var message = Message("id@x");
        var attachment = (await client.FetchAttachmentListAsync("INBOX", message, default))[0];

        using var stream = new MemoryStream();
        await client.DownloadAttachmentAsync("INBOX", message, attachment, stream, default);

        Assert.Equal(Pdf, stream.ToArray());
    }

    [Fact]
    public async Task Body_ComesWithTheImagesItsHtmlRefersTo_ButNotOtherParts()
    {
        using var server = new ScriptedImapServer("id@x");
        using var client = await server.ConnectAsync();

        var body = await client.FetchBodyAsync("INBOX", 7, default);

        Assert.Contains("hello", body.Html);
        Assert.Equal(Logo, Assert.Single(body.EmbeddedImages).Value);
        Assert.Equal("logo@x", Assert.Single(body.EmbeddedImages).Key);
    }

    [Fact]
    public async Task HeadersTellHowToLeaveAMailingList()
    {
        using var server = new ScriptedImapServer("id@x") { WithListHeaders = true };
        using var client = await server.ConnectAsync();

        var header = Assert.Single(await client.FetchHeadersByUidAsync("INBOX", [7], default));

        Assert.Equal("one-click https://x/u", header.Unsubscribe);
    }

    [Fact]
    public async Task InlineImages_AreFoundByContentId_AndUnknownIdsAreLeftOut()
    {
        using var server = new ScriptedImapServer("id@x");
        using var client = await server.ConnectAsync();

        var images = await client.FetchInlineImagesAsync("INBOX", Message("id@x"), ["logo@x", "missing@x"], default);

        Assert.Equal(Logo, Assert.Single(images).Value);
        Assert.Equal("logo@x", Assert.Single(images).Key);
    }

    [Fact]
    public async Task RefusesAnotherMessageThatHasTheSameUid()
    {
        using var server = new ScriptedImapServer("other@x");
        using var client = await server.ConnectAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.FetchAttachmentListAsync("INBOX", Message("id@x"), default));
    }

    [Fact]
    public async Task FindUid_TrustsTheStoredUidOnlyForTheSameMessage()
    {
        using (var server = new ScriptedImapServer("id@x"))
        using (var client = await server.ConnectAsync())
            Assert.Equal(7u, await client.FindUidAsync("INBOX", Message("id@x"), default));

        using (var server = new ScriptedImapServer("other@x"))
        using (var client = await server.ConnectAsync())
        {
            Assert.Equal(9u, await client.FindUidAsync("INBOX", Message("moved@x"), default));
            Assert.Null(await client.FindUidAsync("INBOX", Message("gone@x"), default));
        }
    }

    [Fact]
    public async Task ListStates_IsOnlyTrustedWhenItMatchesTheMessageCount()
    {
        using (var server = new ScriptedImapServer("id@x"))
        using (var client = await server.ConnectAsync())
            Assert.Equal(
                new Dictionary<uint, ServerMessageState> { [7] = new(IsRead: true, IsFlagged: false) },
                await client.ListStatesAsync("INBOX", default));

        foreach (var cutOff in new[] { "SEEN", "UNFLAGGED" })
        {
            using var server = new ScriptedImapServer("id@x") { CutOffSearch = cutOff };
            using var client = await server.ConnectAsync();
            Assert.Null(await client.ListStatesAsync("INBOX", default));
        }
    }

    // STORE FLAGS would replace all of them, i.e. drop "answered" along the way.
    [Fact]
    public async Task SetFlags_OnlyTouchesTheFlagsGiven()
    {
        using var server = new ScriptedImapServer("id@x");
        using var client = await server.ConnectAsync();
        await client.SetFlagsAsync("INBOX", 7, isRead: true, isFlagged: null, default);
        await client.SetFlagsAsync("INBOX", 7, isRead: null, isFlagged: false, default);

        Assert.Equal(
            [@"UID STORE 7 +FLAGS.SILENT (\Seen)", @"UID STORE 7 -FLAGS.SILENT (\Flagged)"],
            server.Commands.Where(c => c.Contains("STORE")));
    }

    [Fact]
    public async Task ListMessageIds_IsOnlyTrustedWhenItMatchesTheMessageCount()
    {
        using (var server = new ScriptedImapServer("id@x"))
        using (var client = await server.ConnectAsync())
            Assert.Equal(new Dictionary<uint, string?> { [7] = "id@x" }, await client.ListMessageIdsAsync("INBOX", default));

        using (var server = new ScriptedImapServer("id@x") { Exists = 2 })
        using (var client = await server.ConnectAsync())
            Assert.Null(await client.ListMessageIdsAsync("INBOX", default));
    }

    [Theory]
    [InlineData(@"* 1 FETCH (FLAGS (\Seen))")] // read on another device
    [InlineData("* 2 EXISTS")]
    public async Task Watcher_ReportsLiveChanges(string update)
    {
        using var server = new ScriptedImapServer("id@x") { LiveUpdate = update };
        await using var watcher = new ImapIdleWatcher();
        var changed = new TaskCompletionSource();
        watcher.FolderChanged += (_, _) => changed.TrySetResult();
        await watcher.StartAsync(server.Account, "p", "INBOX", default);
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Move_WorksAfterALookup_AndReturnsTheNewUid()
    {
        using var server = new ScriptedImapServer("id@x");
        using var client = await server.ConnectAsync();
        await client.FindUidAsync("INBOX", Message("id@x"), default); // opens the folder read-only

        Assert.Equal(42u, await client.MoveAsync("INBOX", 7, "Archive", default));
    }

    [Fact]
    public async Task FetchText_LeavesTheAttachmentsOnTheServer()
    {
        using var server = new ScriptedImapServer("id@x");
        using var client = await server.ConnectAsync();
        var body = await client.FetchTextAsync("INBOX", 7, default);
        Assert.Equal((null, "<p>hello</p>"), (body.Text, body.Html));

        var parts = server.Commands.Where(c => c.Contains("BODY.PEEK[")).ToList();
        Assert.NotEmpty(parts);
        Assert.All(parts, c => Assert.Contains("BODY.PEEK[1.1", c));
    }

    [Fact]
    public async Task Delete_ExpungesOnlyTheMessagesGiven()
    {
        using var server = new ScriptedImapServer("id@x");
        using var client = await server.ConnectAsync();
        await client.DeleteAsync("INBOX", [], default);
        await client.DeleteAsync("INBOX", [7], default);

        Assert.Contains(server.Commands, c => c.StartsWith("UID STORE 7 ") && c.Contains("\\Deleted"));
        Assert.Equal(["UID EXPUNGE 7"], server.Commands.Where(c => c.Contains("EXPUNGE")));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task DeletingAFolder_NeverDeletesMail(bool hasSubfolder, bool ignoresMoves)
    {
        using var server = new ScriptedImapServer("id@x") { HasSubfolder = hasSubfolder, IgnoresMoves = ignoresMoves };
        using var client = await server.ConnectAsync();
        var delete = client.DeleteFolderAsync("Archive", "INBOX", default);

        if (hasSubfolder || ignoresMoves)
            await Assert.ThrowsAsync<InvalidOperationException>(() => delete);
        else
            await delete;
        var commands = server.Commands.Select(c => c.Replace("\"", "")).ToList();
        Assert.Equal(hasSubfolder || ignoresMoves ? -1 : commands.Count - 1, commands.IndexOf("DELETE Archive"));
        Assert.Equal(!hasSubfolder, commands.Contains("UID MOVE 7 INBOX"));
    }

    [Fact]
    public async Task DeletingAGmailLabel_LeavesItsMessagesAlone()
    {
        using var server = new ScriptedImapServer("id@x") { IsGmail = true };
        using var client = await server.ConnectAsync();
        await client.DeleteFolderAsync("Archive", "INBOX", default);

        Assert.Equal("DELETE Archive", server.Commands.Last().Replace("\"", ""));
        Assert.DoesNotContain(server.Commands, c => c.Contains("MOVE") || c.Contains("STORE") || c.Contains("EXPUNGE"));
    }

    [Fact]
    public async Task Folders_AreFoundOrNot()
    {
        using var server = new ScriptedImapServer("id@x");
        using var client = await server.ConnectAsync();
        Assert.True(await client.FolderExistsAsync("Archive", default));
        Assert.False(await client.FolderExistsAsync("Gone", default));
    }

    [Fact]
    public async Task Folders_AreCreatedAndRenamed()
    {
        using var server = new ScriptedImapServer("id@x");
        using var client = await server.ConnectAsync();

        await client.CreateFolderAsync("New", default);
        Assert.Equal(("New", '/'), await client.RenameFolderAsync("Archive", "New", default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RenameFolderAsync("Archive", "a/b", default));

        var commands = server.Commands.Select(c => c.Replace("\"", "")).ToList();
        Assert.Contains("CREATE New", commands);
        Assert.Contains("RENAME Archive New", commands);
    }

    private static MailMessage Message(string messageId) => new()
    {
        Id = Guid.NewGuid(), AccountId = Guid.NewGuid(), FolderId = Guid.NewGuid(), Uid = 7, MessageId = messageId,
        Subject = "", FromDisplay = "", FromAddress = "", ToRecipients = "", Date = DateTimeOffset.UtcNow,
    };

    private sealed class ScriptedImapServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly string _messageId;
        public int Exists { get; init; } = 1;
        public bool HasSubfolder { get; init; }
        public bool IsGmail { get; init; }
        private string Extensions => $"{(LiveUpdate is null ? "" : " IDLE")}{(IsGmail ? " X-GM-EXT-1" : "")}";
        public bool IgnoresMoves { get; init; }
        public bool WithListHeaders { get; init; }
        public string? LiveUpdate { get; init; } // sent as soon as the client idles
        public System.Collections.Concurrent.ConcurrentQueue<string> Commands { get; } = new();
        public string? CutOffSearch { get; init; } // answered as if nothing matched

        public ScriptedImapServer(string messageId)
        {
            _messageId = messageId;
            _listener.Start();
            _ = ServeAsync();
        }

        public async Task<ImapAccountClient> ConnectAsync()
        {
            var client = new ImapAccountClient();
            await client.ConnectAsync(Account, "p", new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);
            return client;
        }

        public Account Account => new()
            {
                Id = Guid.NewGuid(), DisplayName = "t", EmailAddress = "t@x",
                ImapHost = "127.0.0.1", ImapPort = ((IPEndPoint)_listener.LocalEndpoint).Port,
                ImapSecurity = SecurityMode.None, ImapUsername = "t",
                SmtpHost = "x", SmtpPort = 25, SmtpSecurity = SecurityMode.None, SmtpUsername = "t",
            };

        public void Dispose() => _listener.Stop();

        private async Task ServeAsync()
        {
            using var tcp = await _listener.AcceptTcpClientAsync();
            using var reader = new StreamReader(tcp.GetStream(), Encoding.ASCII);
            using var writer = new StreamWriter(tcp.GetStream(), new ASCIIEncoding()) { AutoFlush = true, NewLine = "\r\n" };
            await writer.WriteLineAsync($"* OK [CAPABILITY IMAP4rev1 MOVE UIDPLUS{Extensions}] ready");

            while (await reader.ReadLineAsync() is { } line)
            {
                var tag = line.Split(' ')[0];
                var command = line[(tag.Length + 1)..];
                Commands.Enqueue(command);
                if (command == "IDLE")
                {
                    await writer.WriteLineAsync($"+ idling\r\n{LiveUpdate}");
                    await reader.ReadLineAsync(); // DONE
                }
                if (command.StartsWith("CAPABILITY"))
                    await writer.WriteLineAsync($"* CAPABILITY IMAP4rev1 MOVE UIDPLUS{Extensions}");
                else if (command.StartsWith("LIST") && command.Contains('%'))
                {
                    if (HasSubfolder)
                        await writer.WriteLineAsync("* LIST () \"/\" Archive/Sub");
                }
                else if (command.StartsWith("LIST") && command.EndsWith("New"))
                    await writer.WriteLineAsync("* LIST () \"/\" New");
                else if (command.StartsWith("LIST") && command.Contains("Gone"))
                {
                }
                else if (command.StartsWith("LIST"))
                    await writer.WriteLineAsync(command.Contains("INBOX") ? "* LIST () \"/\" INBOX" : command.Contains("Archive") ? "* LIST () \"/\" Archive" : "* LIST (\\Noselect) \"/\" \"\"");
                else if (command.StartsWith("EXAMINE") || command.StartsWith("SELECT"))
                    await writer.WriteLineAsync($"* {Exists} EXISTS\r\n* OK [UIDVALIDITY 1] ok\r\n* FLAGS (\\Seen)");
                else if (command.Contains("LIST-UNSUBSCRIBE", StringComparison.OrdinalIgnoreCase) && WithListHeaders)
                {
                    const string headers = "List-Unsubscribe: <mailto:u@x>,\r\n <https://x/u>\r\nList-Unsubscribe-Post: List-Unsubscribe=One-Click\r\n\r\n";
                    await writer.WriteLineAsync(
                        $"* 1 FETCH (UID 7 RFC822.SIZE 1 ENVELOPE (NIL \"s\" NIL NIL NIL NIL NIL NIL NIL \"<{_messageId}>\") BODY[HEADER.FIELDS (REFERENCES LIST-UNSUBSCRIBE LIST-UNSUBSCRIBE-POST)] {{{headers.Length}}}\r\n{headers})");
                }
                else if (command.Contains("BODYSTRUCTURE"))
                    await writer.WriteLineAsync(
                        $"* 1 FETCH (UID 7 ENVELOPE (NIL \"s\" NIL NIL NIL NIL NIL NIL NIL \"<{_messageId}>\") BODYSTRUCTURE ({Structure} \"mixed\" (\"boundary\" \"m\") NIL NIL NIL))");
                else if (command.StartsWith("UID SEARCH") && command.Split(' ')[^1] is "SEEN" or "UNSEEN" or "FLAGGED" or "UNFLAGGED")
                    await writer.WriteLineAsync(
                        command.Split(' ')[^1] is "SEEN" or "UNFLAGGED" && !command.EndsWith(" " + CutOffSearch) ? "* SEARCH 7" : "* SEARCH");
                else if (command == "UID SEARCH ALL")
                    await writer.WriteLineAsync("* SEARCH 7");
                else if (command.StartsWith("UID SEARCH"))
                    await writer.WriteLineAsync(command.Contains("moved@x") ? "* SEARCH 8 9" : "* SEARCH");
                else if (command.StartsWith("UID FETCH 8")) // 8 only contains the id searched for
                    await writer.WriteLineAsync(
                        "* 2 FETCH (UID 8 RFC822.SIZE 1 ENVELOPE (NIL \"s\" NIL NIL NIL NIL NIL NIL NIL \"<re-moved@x>\"))\r\n" +
                        "* 3 FETCH (UID 9 RFC822.SIZE 1 ENVELOPE (NIL \"s\" NIL NIL NIL NIL NIL NIL NIL \"<moved@x>\"))");
                else if (command.StartsWith("FETCH 1:*") && command.Contains("ENVELOPE"))
                    await writer.WriteLineAsync(
                        $"* 1 FETCH (UID 7 ENVELOPE (NIL \"s\" NIL NIL NIL NIL NIL NIL NIL \"<{_messageId}>\"))");
                else if (command.StartsWith("UID FETCH 7") && command.Contains("ENVELOPE"))
                    await writer.WriteLineAsync(
                        $"* 1 FETCH (UID 7 RFC822.SIZE 1 ENVELOPE (NIL \"s\" NIL NIL NIL NIL NIL NIL NIL \"<{_messageId}>\"))");
                else if (command.StartsWith("UID MOVE 7") && IgnoresMoves)
                {
                }
                else if (command.StartsWith("UID MOVE 7"))
                    await writer.WriteLineAsync("* OK [COPYUID 1 7 42] moved\r\n* 1 EXPUNGE");
                else if (command.Contains("BODY.PEEK[]"))
                    await writer.WriteLineAsync($"* 1 FETCH (UID 7 BODY[] {{{FullMessage.Length}}}\r\n{FullMessage})");
                else if (command.Contains("BODY.PEEK[1.1"))
                    await WritePartAsync(writer, command, "text/html", "<p>hello</p>"u8.ToArray());
                else if (command.Contains("BODY.PEEK[2"))
                    await WritePartAsync(writer, command, "application/pdf", Pdf);
                else if (command.Contains("BODY.PEEK[1.2"))
                    await WritePartAsync(writer, command, "image/png", Logo);

                await writer.WriteLineAsync(command.StartsWith("EXAMINE") ? $"{tag} OK [READ-ONLY] done"
                    : command.StartsWith("SELECT") ? $"{tag} OK [READ-WRITE] done" : $"{tag} OK done");
            }
        }

        private static async Task WritePartAsync(StreamWriter writer, string command, string type, byte[] content)
        {
            var sections = Regex.Matches(command, @"BODY\.PEEK\[([^\]]+)\]").Select(m => m.Groups[1].Value).Select(section =>
            {
                var data = section.EndsWith("MIME")
                    ? $"Content-Type: {type}\r\nContent-Transfer-Encoding: base64\r\n\r\n"
                    : Convert.ToBase64String(content);
                return $"BODY[{section}] {{{data.Length}}}\r\n{data}";
            });
            await writer.WriteLineAsync($"* 1 FETCH (UID 7 {string.Join(' ', sections)})");
        }
    }
}

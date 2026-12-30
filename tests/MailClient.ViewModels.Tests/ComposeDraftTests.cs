using System.Text.Json;
using MailClient.Core;
using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.ViewModels.Compose;
using MimeKit;
using Xunit;
using Stub = MailClient.ViewModels.Tests.ReadingPaneAttachmentTests.Stub;

namespace MailClient.ViewModels.Tests;

public sealed class ComposeDraftTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("mailclient-test-").FullName;
    private readonly List<OutboxAction> _queued = [];
    private readonly Dictionary<Guid, Draft> _drafts = [];
    private readonly Account _first = NewAccount("first@example.test", "山田\n営業部");
    private readonly Account _second = NewAccount("second@example.test", null);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static Account NewAccount(string address, string? signature) => new()
    {
        Id = Guid.NewGuid(), DisplayName = "", EmailAddress = address, Signature = signature,
        ImapHost = "", ImapPort = 1, ImapSecurity = SecurityMode.None, ImapUsername = "",
        SmtpHost = "", SmtpPort = 1, SmtpSecurity = SecurityMode.None, SmtpUsername = "",
    };

    private MailMessage Source() => new()
    {
        Id = Guid.NewGuid(), AccountId = _first.Id, FolderId = Guid.NewGuid(), Uid = 1, MessageId = "b@x", References = "a@x",
        Subject = "hi", FromDisplay = "", FromAddress = "a@example.test", ToRecipients = "", Date = DateTimeOffset.UtcNow,
    };

    private IDraftStore DraftStore() => Stub.Of<IDraftStore>((method, args) =>
    {
        switch (method)
        {
            case "SaveAsync": _drafts[((Draft)args[0]!).Id] = (Draft)args[0]!; return Task.CompletedTask;
            case "DeleteAsync": _drafts.Remove((Guid)args[0]!); return Task.CompletedTask;
            default: return Task.FromResult<IReadOnlyList<Draft>>(_drafts.Values.ToList());
        }
    });

    private IOutboxStore OutboxStore() => Stub.Of<IOutboxStore>((method, args) =>
    {
        if (method == "GetUnsentAsync")
            return Task.FromResult<IReadOnlyList<OutboxAction>>(_queued.ToList());
        _queued.Add((OutboxAction)args[0]!);
        return Task.CompletedTask;
    });

    private ComposeViewModel NewViewModel() => new(
        Stub.Of<IAccountStore>((method, args) => method == "GetAllAsync"
            ? Task.FromResult<IReadOnlyList<Account>>([_first, _second])
            : Task.FromResult<Account?>((Guid)args[0]! == _first.Id ? _first : _second)),
        OutboxStore(), new FakeOutboxProcessor(), new AppDataPaths(_root), DraftStore(),
        Stub.Of<IContactStore>((_, _) => Task.FromResult<IReadOnlyList<Contact>>([])));

    private const string Png = "data:image/png;base64,iVBORw0KGgo=";

    [Fact]
    public async Task AFormattedMessage_CarriesItsPictures_AndCanBeTakenBack()
    {
        var viewModel = NewViewModel();
        await viewModel.PrepareNewAsync(_first.Id);
        viewModel.StartFormatting();
        Assert.False(viewModel.HasChanges);
        viewModel.To = "a@x";
        viewModel.UpdateFromEditor = () =>
        {
            viewModel.HtmlBody = $"<div>a <b onclick=\"x()\">bold</b> <a href=\"https://x.test/\">link</a></div><div><img src=\"{Png}\"></div>"
                + "<img src=\"https://x.test/t.png\"><script>x()</script>";
            return Task.CompletedTask;
        };
        await viewModel.SendCommand.ExecuteAsync(null);
        Assert.Null(viewModel.ErrorMessage);

        var message = await MimeMessage.LoadAsync(JsonSerializer.Deserialize<OutboxSendPayload>(_queued[0].PayloadJson!)!.EmlFilePath);
        Assert.Equal("a bold link <https://x.test/>", message.TextBody.Trim());
        var picture = Assert.Single(message.BodyParts.OfType<MimePart>(), p => p.ContentType.IsMimeType("image", "png"));
        Assert.Contains($"cid:{picture.ContentId}", message.HtmlBody);
        Assert.DoesNotContain("x()", message.HtmlBody);
        Assert.DoesNotContain("t.png", message.HtmlBody);
        Assert.Empty(message.Attachments);

        var outgoing = new OutgoingViewModel(OutboxStore(), new FakeOutboxProcessor(), DraftStore(), new AppDataPaths(_root), new FakeUiDispatcher());
        await outgoing.RefreshAsync();
        var html = RichText.FromMessage(message)!;
        Assert.Equal($"<div>a <b>bold</b> <a href=\"https://x.test/\">link</a></div><div><img src=\"{Png}\"></div>", html);
        Assert.Equal(html, RichText.Clean(html));
    }

    [Fact]
    public async Task AFormattedMessage_KeepsQuotes_AndFollowsTheAccount()
    {
        var viewModel = NewViewModel();
        await viewModel.PrepareNewAsync(_first.Id);
        viewModel.Body = "a  <b>\n\n> q\n> > r" + viewModel.Body;
        var text = viewModel.Body;
        viewModel.StartFormatting();
        Assert.Contains("a &nbsp;&lt;b&gt;", viewModel.HtmlBody);
        Assert.Contains("<blockquote><div>q</div><blockquote><div>r</div></blockquote></blockquote>", viewModel.HtmlBody);

        var outdated = 0;
        viewModel.EditorOutdated += (_, _) => outdated++;
        viewModel.SelectedAccount = _second;
        Assert.DoesNotContain("山田", viewModel.HtmlBody);
        viewModel.SelectedAccount = _first;
        Assert.Contains("山田", viewModel.HtmlBody);
        Assert.Equal(2, outdated);

        await viewModel.SaveDraftAsync();
        var draft = Assert.Single(_drafts.Values);
        var opened = NewViewModel();
        opened.Open(draft);
        Assert.Equal((viewModel.HtmlBody, false), (opened.HtmlBody, opened.HasChanges));

        await opened.StopFormattingAsync();
        Assert.False(opened.IsFormatted);
        Assert.Equal(text.Replace("  ", " ").Split('\n').Where(l => l.Length > 0), opened.Body.Split('\n').Where(l => l.Trim(' ', '>').Length > 0));
    }

    [Fact]
    public void PastedContent_IsReducedToWhatBelongsInAMessage()
    {
        Assert.Equal("<p style=\"color: red\">a<b>c</b></p>", RichText.Clean(
            "<style>x{}</style><o:p><p class=\"Mso\" style=\"color: red\" onfocus=\"x\">a<custom><b style=\"background:url(//x)\">c</b></custom></p></o:p><!--x--><iframe src=\"//x\"></iframe>"));
        Assert.Equal("<a>x</a>", RichText.Clean("<a href=\"java&#115;cript:x()\">x</a>"));
        Assert.Equal("", RichText.Clean("<img src=\"data:image/svg+xml;base64,AAAA\">"));
    }

    private static Task<string?> Quote(string html) => QuotedHtml.CreateAsync(html, _ => Task.FromResult<byte[]?>(null));

    [Theory]
    // Style sheets: by weight, then order, and the element's own on top.
    [InlineData("<style>.a{color:red;margin:0} p{color:blue;font-weight:bold} #i{margin:1px}</style><p class='x a' id=i style='color:green'>t</p>",
        "<div><p id style=\"font-weight:bold;margin:1px;color:green\">t</p></div>")]
    [InlineData("<style>p{color:red !important}</style><p style='color:green'>t</p>", "<div><p style=\"color:red !important\">t</p></div>")]
    [InlineData("<style>/*x*/@import 'a';@media print{p{color:red}} p,td{color:blue}</style><p>t</p>", "<div><p style=\"color:blue\">t</p></div>")]
    [InlineData("<style>.h{display:none}</style><div class=h>secret</div><p>t</p>", "<div><p>t</p></div>")]
    // Only what's harmful goes, not everything next to it.
    [InlineData("<p style=\"color:red;background:url('//x/a;b.png');position:fixed\">t</p>", "<div><p style=\"color:red\">t</p></div>")]
    // Pictures from elsewhere, also hidden in other ways.
    [InlineData("<p>t<img src='https://x.test/p.gif'><img src='//x.test/p.gif' alt='A &amp; B' srcset='//x.test/q.gif'></p>", "<div><p>tA &amp; B</p></div>")]
    [InlineData("<html><head><title>no</title></head><body bgcolor='#eee' text=black style='margin:0' onload='x()'><center><table bgcolor=red><tr><td>t</table></center></body></html>",
        "<div style=\"background-color:#eee;color:black;margin:0\"><div align=\"center\"><table bgcolor=red><tr><td>t</td></tr></table></div></div>")]
    [InlineData("<section>a</section><custom><i>b</i>c<u>d</u></custom>", "<div><div>a</div><i>b</i>c<u>d</u></div>")]
    [InlineData("<img src='https://x.test/p.gif'>", null)]
    [InlineData("<script>x()</script>", null)]
    public async Task AQuote_KeepsHowItLooked(string html, string? expected) =>
        Assert.Equal(expected?.Replace("<p id ", "<p "), (await Quote(html))?.Replace('\'', '"'));

    [Fact]
    public async Task AFormattedReply_QuotesTheOriginal_WithoutTheUserHavingChangedAnything()
    {
        var viewModel = NewViewModel();
        await viewModel.PrepareAsync(ComposeMode.Reply, Source(), "t", "<div><p style=\"color:red\">t</p></div>");
        Assert.True(viewModel.IsFormatted);
        Assert.False(viewModel.HasChanges);
        Assert.StartsWith("<div><br></div><div><br></div><div>山田</div>", viewModel.HtmlBody);
        Assert.EndsWith(" wrote:</div><blockquote style=\"margin:0 0 0 4px;padding-left:10px;border-left:2px solid #bbb;color:inherit\"><div><p style=\"color:red\">t</p></div></blockquote>", viewModel.HtmlBody);
        Assert.Equal(viewModel.HtmlBody, RichText.Clean(viewModel.HtmlBody!));

        await viewModel.StopFormattingAsync();
        Assert.EndsWith("wrote:\n\n> t", viewModel.Body);

        var forward = NewViewModel();
        await forward.PrepareAsync(ComposeMode.Forward, Source(), "t", "<div>t</div>");
        Assert.EndsWith("<div>Subject: hi</div><div><br></div><div>t</div>", forward.HtmlBody);
    }

    [Theory]
    [InlineData("資料を添付します", false, true)]
    [InlineData("Please see the attached file", true, true)]
    [InlineData("了解しました", false, false)]
    [InlineData("I am attached-free", false, true)]
    [InlineData("reattachable", false, false)]
    public async Task AMissingAttachment_IsAskedAbout(string text, bool formatted, bool expected)
    {
        // Neither what is quoted nor the signature counts.
        _first.Signature = "添付ファイルは暗号化しています";
        foreach (var mode in new[] { ComposeMode.Reply, ComposeMode.Forward })
        {
            var viewModel = NewViewModel();
            await viewModel.PrepareAsync(mode, Source(), "添付をご覧ください", formatted ? "<div>添付をご覧ください</div>" : null);
            viewModel.To = "a@example.test";
            if (formatted)
                viewModel.HtmlBody = $"<div>{text}</div>{viewModel.HtmlBody}";
            else
                viewModel.Body = (text + viewModel.Body).Replace('\n', '\r'); // as the text box has it
            var (asked, answer) = (0, false);
            viewModel.ConfirmWithoutAttachment = () => { asked++; return Task.FromResult(answer); };

            _queued.Clear();
            await viewModel.SendCommand.ExecuteAsync(null);
            Assert.Equal((expected ? 1 : 0, !expected), (asked, viewModel.IsQueued));
            if (!expected)
                continue;

            answer = true;
            await viewModel.ScheduleCommand.ExecuteAsync(DateTimeOffset.Now.AddHours(1));
            Assert.Equal((2, true), (asked, viewModel.IsQueued));
            Assert.Single(_queued);
        }
    }

    [Fact]
    public async Task AnAttachment_NeedsNoQuestion()
    {
        var path = Path.Combine(_root, "a.txt");
        File.WriteAllText(path, "x");
        var viewModel = NewViewModel();
        await viewModel.PrepareNewAsync(_first.Id);
        (viewModel.To, viewModel.Body) = ("a@example.test", "添付します");
        viewModel.AddFiles([path]);
        viewModel.ConfirmWithoutAttachment = () => throw new InvalidOperationException();
        await viewModel.SendCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsQueued);
    }

    [Fact]
    public async Task Templates_AreWrittenChangedAndDeleted()
    {
        var saved = new Dictionary<Guid, MessageTemplate>();
        var viewModel = new TemplatesViewModel(Stub.Of<ITemplateStore>((method, args) =>
        {
            if (method == "SaveAsync")
                saved[((MessageTemplate)args[0]!).Id] = (MessageTemplate)args[0]!;
            else if (method == "DeleteAsync")
                saved.Remove((Guid)args[0]!);
            else
                return Task.FromResult<IReadOnlyList<MessageTemplate>>(saved.Values.ToList());
            return Task.CompletedTask;
        }));
        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.NotNull(viewModel.ErrorMessage);

        (viewModel.Name, viewModel.Text) = (" お礼 ", "ありがとう\rございます\r");
        await viewModel.SaveCommand.ExecuteAsync(null);
        var template = Assert.Single(viewModel.Templates);
        Assert.Equal(("お礼", "ありがとう\nございます", "", null), (template.Name, template.Text, viewModel.Name, viewModel.ErrorMessage));

        viewModel.Edit(template);
        viewModel.Text = "b";
        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.Equal(template with { Text = "b" }, Assert.Single(viewModel.Templates));
        Assert.False(viewModel.IsEditing);

        viewModel.Edit(viewModel.Templates[0]);
        await viewModel.DeleteAsync(viewModel.Templates[0]);
        Assert.Empty(viewModel.Templates);
        Assert.Equal((false, ""), (viewModel.IsEditing, viewModel.Name));
    }

    [Fact]
    public async Task ATimeToSendAt_CanBeChosen()
    {
        var viewModel = NewViewModel();
        await viewModel.PrepareNewAsync(_first.Id);
        viewModel.To = "a@x";
        await viewModel.ScheduleCommand.ExecuteAsync(DateTimeOffset.Now.AddMinutes(-1));
        Assert.NotNull(viewModel.ErrorMessage);
        Assert.Empty(_queued);

        var time = DateTimeOffset.Now.AddDays(2);
        await viewModel.ScheduleCommand.ExecuteAsync(time);
        Assert.True(Assert.Single(_queued) is { IsScheduled: true });
        Assert.Equal(time, _queued[0].NotBefore);
        Assert.True(viewModel.IsQueued);
    }

    [Fact]
    public async Task SendingTwiceAtOnce_SendsOnce()
    {
        var viewModel = NewViewModel();
        await viewModel.PrepareNewAsync(_first.Id);
        viewModel.To = "a@x";
        viewModel.StartFormatting();
        var editor = new TaskCompletionSource();
        viewModel.UpdateFromEditor = () => editor.Task;
        var later = viewModel.ScheduleCommand.ExecuteAsync(DateTimeOffset.Now.AddDays(1));
        var now = viewModel.SendCommand.ExecuteAsync(null);
        editor.SetResult();
        await Task.WhenAll(later, now);
        await viewModel.SendCommand.ExecuteAsync(null);
        Assert.True(Assert.Single(_queued).IsScheduled);
    }

    [Fact]
    public void SuggestedTimes_AreAllAhead()
    {
        static string Of(DateTime now) => string.Join(" ", SendTimes.Suggest(now).Select(t => $"{t.Name}{t.Time.LocalDateTime:dHH}"));
        Assert.Equal("1時間後1315 明日の朝1408 月曜の朝1608", Of(new DateTime(2026, 3, 13, 14, 5, 9))); // Friday
        Assert.Equal("1時間後1506 今日の朝1508 明日の朝1608", Of(new DateTime(2026, 3, 15, 5, 0, 0))); // Sunday
        Assert.Equal("1時間後1610 明日の朝1708 月曜の朝2308", Of(new DateTime(2026, 3, 16, 9, 0, 0))); // Monday
        Assert.Equal("3/13(金) 14:05", SendTimes.Describe(new DateTimeOffset(new DateTime(2026, 3, 13, 14, 5, 0))));
    }

    [Fact]
    public async Task NewMessage_HasTheSignature_AndFollowsTheAccount()
    {
        var viewModel = NewViewModel();
        await viewModel.PrepareNewAsync(_first.Id);
        Assert.Equal("\n\n山田\n営業部", viewModel.Body);

        viewModel.SelectedAccount = _second;
        Assert.Equal("", viewModel.Body);
        viewModel.SelectedAccount = _first;
        Assert.False(viewModel.HasChanges);

        viewModel.Body = "本文\r\r山田\r営業部"; // as edited in a TextBox
        Assert.True(viewModel.HasChanges);
        viewModel.SelectedAccount = _second;
        Assert.Equal("本文", viewModel.Body);
    }

    [Fact]
    public async Task Reply_PutsTheSignatureAboveTheQuote()
    {
        var viewModel = NewViewModel();
        await viewModel.PrepareAsync(ComposeMode.Reply, Source(), "元の文");
        Assert.True(viewModel.Body.IndexOf("営業部") < viewModel.Body.IndexOf("元の文"));
        Assert.StartsWith("\n\n山田", viewModel.Body);
        Assert.False(viewModel.HasChanges);
    }

    [Fact]
    public async Task Typing_IsSavedByItself_AndSendingRemovesTheDraft()
    {
        var viewModel = NewViewModel();
        await viewModel.PrepareNewAsync(_first.Id);
        viewModel.To = "b@example.test";
        for (var i = 0; i < 100 && _drafts.Count == 0; i++)
            await Task.Delay(100);
        Assert.Equal("b@example.test", Assert.Single(_drafts).Value.To);

        await viewModel.SendCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsQueued);
        Assert.Empty(_drafts);
        Assert.False(viewModel.HasChanges);
    }

    [Fact]
    public async Task ReopenedDraft_KeepsEverything_AndStaysWhenClosedUnchanged()
    {
        var file = Path.Combine(_root, "a.txt");
        File.WriteAllText(file, "x");
        var source = Source();
        var viewModel = NewViewModel();
        await viewModel.PrepareAsync(ComposeMode.Reply, source, "q");
        viewModel.Body = "続き\r次の行";
        viewModel.AddFiles([file]);
        await viewModel.SaveAndCloseAsync();

        var reopened = NewViewModel();
        reopened.Open(Assert.Single(_drafts).Value);
        Assert.Equal("続き\n次の行", reopened.Body);
        Assert.False(reopened.HasChanges);
        await reopened.CloseUnchangedAsync();
        Assert.Single(_drafts);

        var again = NewViewModel();
        again.Open(_drafts.Values.Single());
        await again.SendCommand.ExecuteAsync(null);
        var payload = JsonSerializer.Deserialize<OutboxSendPayload>(Assert.Single(_queued).PayloadJson!)!;
        Assert.Equal(source.Id, payload.AnswersMessageId);
        var sent = MimeMessage.Load(payload.EmlFilePath);
        Assert.Equal("b@x", sent.InReplyTo);
        Assert.Equal(["a@x", "b@x"], sent.References);
        Assert.Single(sent.Attachments);
    }

    [Fact]
    public async Task Discarding_RemovesWhatWasSaved()
    {
        var viewModel = NewViewModel();
        await viewModel.PrepareNewAsync(_first.Id);
        viewModel.Subject = "x";
        await viewModel.SaveDraftAsync();
        await viewModel.DiscardAsync();
        await viewModel.SaveDraftAsync();
        Assert.Empty(_drafts);
    }

    [Fact]
    public async Task Bcc_AloneIsEnough_AndSurvivesADraft()
    {
        var viewModel = NewViewModel();
        await viewModel.PrepareNewAsync(_first.Id);
        viewModel.Bcc = "hidden@example.test";
        Assert.True(viewModel.HasChanges);
        await viewModel.SaveAndCloseAsync();

        var reopened = NewViewModel();
        reopened.Open(_drafts.Values.Single());
        Assert.True(reopened.IsBccVisible);
        await reopened.SendCommand.ExecuteAsync(null);
        var payload = JsonSerializer.Deserialize<OutboxSendPayload>(Assert.Single(_queued).PayloadJson!)!;
        Assert.Equal("hidden@example.test", Assert.Single(MimeMessage.Load(payload.EmlFilePath).Bcc.Mailboxes).Address);
    }

    [Fact]
    public async Task AMistypedAddress_IsReportedBeforeSending()
    {
        var viewModel = NewViewModel();
        await viewModel.PrepareNewAsync(_first.Id);
        viewModel.To = "b@example.test; tanaka";
        await viewModel.SendCommand.ExecuteAsync(null);
        Assert.Contains("tanaka", viewModel.ErrorMessage);
        Assert.Empty(_queued);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EditingAnUnsentMessage_MakesItADraft_UnlessItWentOutMeanwhile(bool isStillQueued)
    {
        var file = Path.Combine(_root, "a.txt");
        File.WriteAllText(file, "content");
        var viewModel = NewViewModel();
        await viewModel.PrepareNewAsync(_first.Id);
        (viewModel.To, viewModel.Subject, viewModel.Body) = ("wrong@example.test", "件名", "一\r二");
        viewModel.AddFiles([file]);
        await viewModel.SendCommand.ExecuteAsync(null);
        File.Delete(file);

        var processor = Stub.Of<IOutboxProcessor>((method, _) =>
            method == "CancelSendAsync" ? Task.FromResult(isStillQueued) : null);
        var outgoing = new OutgoingViewModel(OutboxStore(), processor, DraftStore(), new AppDataPaths(_root), new FakeUiDispatcher());
        await outgoing.RefreshAsync();
        var item = Assert.Single(outgoing.Unsent);
        Assert.Equal(("件名", "wrong@example.test"), (item.Subject, item.Recipients));

        var draft = await outgoing.EditUnsentAsync(item);
        if (!isStillQueued)
        {
            Assert.Null(draft);
            Assert.NotNull(outgoing.ErrorMessage);
            Assert.Empty(_drafts);
            return;
        }
        Assert.Equal(("wrong@example.test", "件名", "一\n二"), (draft!.To, draft.Subject, draft.Body));
        Assert.Equal("content", File.ReadAllText(Assert.Single(draft.Attachments).Path!));
        Assert.Single(_drafts);
    }

    [Fact]
    public void Suggestions_AreForTheAddressBeingTyped()
    {
        Contact[] contacts = [new("taro@x.jp", "山田太郎"), new("hanako@x.jp", "山田花子")];
        Assert.Equal(2, RecipientText.Suggest("山田", contacts).Count);
        Assert.Equal("hanako@x.jp", Assert.Single(RecipientText.Suggest("taro@x.jp; 山", contacts)).Address);
        Assert.Empty(RecipientText.Suggest("taro@x.jp; ", contacts));
        Assert.Equal("taro@x.jp; hanako@x.jp; ", RecipientText.Complete("taro@x.jp; 山", "hanako@x.jp"));
        Assert.Equal("taro@x.jp; ", RecipientText.Complete("ta", "taro@x.jp"));
    }
}

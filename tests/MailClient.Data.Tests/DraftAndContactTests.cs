using MailClient.Core.Models;
using MailClient.Data.Repositories;
using Xunit;

namespace MailClient.Data.Tests;

public sealed class DraftAndContactTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"mailclient-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(_path);
    }

    [Fact]
    public async Task TemplatesRoundTrip()
    {
        var db = new MailDbContext(_path);
        await db.MigrateAsync();
        var templates = new TemplateRepository(db);
        var (first, second) = (new MessageTemplate(Guid.NewGuid(), "a", "一\n二"), new MessageTemplate(Guid.NewGuid(), "b", "三"));
        await templates.SaveAsync(second, default);
        await templates.SaveAsync(first with { Text = "x" }, default);
        await templates.SaveAsync(first, default);
        Assert.Equal([first, second], await templates.GetAllAsync(default));
        await templates.DeleteAsync(first.Id, default);
        Assert.Equal([second], await templates.GetAllAsync(default));

        var settings = new SettingsRepository(db);
        Assert.True(await settings.GetQuoteFormattingEnabledAsync(default));
        await settings.SetQuoteFormattingEnabledAsync(false, default);
        Assert.False(await settings.GetQuoteFormattingEnabledAsync(default));
    }

    [Fact]
    public async Task DraftsRoundTrip_AndContactsComeFromMail()
    {
        var db = new MailDbContext(_path);
        await db.MigrateAsync();
        var account = new Account
        {
            Id = Guid.NewGuid(), DisplayName = "", EmailAddress = "me@x",
            ImapHost = "", ImapPort = 1, ImapSecurity = SecurityMode.None, ImapUsername = "",
            SmtpHost = "", SmtpPort = 1, SmtpSecurity = SecurityMode.None, SmtpUsername = "",
        };
        await new AccountRepository(db).SaveAsync(account, default);

        var drafts = new DraftRepository(db);
        var draft = new Draft
        {
            Id = Guid.NewGuid(), AccountId = account.Id, To = "a", Cc = "b", Bcc = "c", Subject = "件名", Body = "一\n二", HtmlBody = "<b>一</b>",
            Attachments = [new("a.pdf", "application/pdf", null)], Reply = new(Guid.NewGuid(), "r@x", "q@x r@x"), UpdatedAt = DateTimeOffset.UtcNow,
        };
        await drafts.SaveAsync(draft, default);
        await drafts.SaveAsync(draft with { Body = "三" }, default);
        var read = Assert.Single(await drafts.GetAllAsync(default));
        Assert.Equal(draft.Attachments, read.Attachments);
        Assert.Equal(draft with { Body = "三", Attachments = read.Attachments }, read);
        await drafts.DeleteAsync(draft.Id, default);
        Assert.Empty(await drafts.GetAllAsync(default));

        var messages = new MessageRepository(db);
        uint uid = 0;
        foreach (var use in new[] { MailFolderSpecialUse.Inbox, MailFolderSpecialUse.Sent })
        {
            var folder = new MailFolder { Id = Guid.NewGuid(), AccountId = account.Id, ImapFullName = $"{use}", DisplayName = "", SpecialUse = use };
            await new FolderRepository(db).SaveAsync(folder, default);
            Task Add(string from, string name, string to) => messages.SaveAsync(new MailMessage
            {
                Id = Guid.NewGuid(), AccountId = account.Id, FolderId = folder.Id, Uid = ++uid, Subject = "",
                FromDisplay = name, FromAddress = from, ToRecipients = to, Date = DateTimeOffset.UtcNow.AddMinutes(uid),
            }, default);
            if (use == MailFolderSpecialUse.Inbox)
            {
                await Add("shop@x", "店", "me@x");
                await Add("shop@x", "新しい店名", "me@x");
                await Add("no-reply@x", "自動", "me@x");
                await Add("friend@x", "友人", "me@x");
            }
            else
            {
                await Add("me@x", "", "Friend@x; other@x");
                await Add("me@x", "", "friend@x");
            }
        }

        var contacts = await new ContactRepository(db).GetAllAsync(default);
        Assert.Equal(["friend@x", "other@x"], contacts.Take(2).Select(c => c.Address.ToLowerInvariant()));
        Assert.Equal("友人", contacts[0].Name);
        Assert.Equal("新しい店名", contacts.Single(c => c.Address == "shop@x").Name);
        Assert.DoesNotContain(contacts, c => c.Address == "no-reply@x");
    }
}

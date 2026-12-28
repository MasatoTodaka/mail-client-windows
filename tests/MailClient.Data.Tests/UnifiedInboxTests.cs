using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.Data.Repositories;
using MailClient.Data.Search;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MailClient.Data.Tests;

public sealed class UnifiedInboxTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
    private readonly MailDbContext _db;
    private readonly MessageRepository _messages;

    public UnifiedInboxTests()
    {
        _db = new MailDbContext(_path);
        _messages = new MessageRepository(_db);
    }

    private async Task<MailFolder> AddAccountAsync()
    {
        var account = new Account
        {
            Id = Guid.NewGuid(), DisplayName = "", EmailAddress = "",
            ImapHost = "", ImapPort = 1, ImapSecurity = SecurityMode.None, ImapUsername = "",
            SmtpHost = "", SmtpPort = 1, SmtpSecurity = SecurityMode.None, SmtpUsername = "",
        };
        await new AccountRepository(_db).SaveAsync(account, default);
        return await AddFolderAsync(account.Id, MailFolderSpecialUse.Inbox);
    }

    private async Task<MailFolder> AddFolderAsync(Guid accountId, MailFolderSpecialUse use)
    {
        var folder = new MailFolder { Id = Guid.NewGuid(), AccountId = accountId, DisplayName = "f", ImapFullName = use.ToString(), SpecialUse = use };
        await new FolderRepository(_db).SaveAsync(folder, default);
        return folder;
    }

    private async Task<Guid> AddAsync(MailFolder folder, string subject, string date, string from = "a@x", bool hasAttachments = false)
    {
        var message = new MailMessage
        {
            Id = Guid.NewGuid(), AccountId = folder.AccountId, FolderId = folder.Id, Uid = (uint)Random.Shared.Next(1, int.MaxValue), Subject = subject,
            FromDisplay = "", FromAddress = from, ToRecipients = "", Date = DateTimeOffset.Parse(date), HasAttachments = hasAttachments,
        };
        await _messages.SaveAsync(message, default);
        return message.Id;
    }

    [Fact]
    public async Task InboxesOfAllAccounts_AreInOrder_WhateverTheTimeZone()
    {
        await _db.MigrateAsync();
        var (a, b) = (await AddAccountAsync(), await AddAccountAsync());
        await AddAsync(a, "1", "2026-03-04T09:30:00+09:00");
        await AddAsync(b, "2", "2026-03-04T01:00:00+00:00");
        await AddAsync(a, "3", "2026-03-04T10:30:00+09:00");
        await AddAsync(await AddFolderAsync(a.AccountId, MailFolderSpecialUse.Archive), "x", "2026-03-04T10:30:00+09:00");

        Assert.Equal(["3", "2", "1"], (await _messages.GetInboxesPageAsync(0, 10, default)).Select(m => m.Subject));
        Assert.Equal(["2"], (await _messages.GetInboxesPageAsync(1, 1, default)).Select(m => m.Subject));
        Assert.Equal(3, (await new FolderRepository(_db).GetAllAsync(default)).Count);
    }

    [Fact]
    public async Task StoredDates_AreConverted()
    {
        await _db.MigrateAsync();
        var id = await AddAsync(await AddAccountAsync(), "1", "2026-03-04T09:30:15+09:00");
        await using (var connection = _db.CreateConnection())
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE messages SET date = '2026-03-04T01:30:15.0000000+09:00';" + await ScriptAsync("0016_utc_dates.sql");
            await command.ExecuteNonQueryAsync();
        }

        Assert.Equal(DateTimeOffset.Parse("2026-03-03T16:30:15Z"), (await _messages.GetByIdAsync(id, default))!.Date);
        await using var check = _db.CreateConnection();
        await check.OpenAsync();
        await using var select = check.CreateCommand();
        select.CommandText = "SELECT date FROM messages;";
        Assert.Equal("2026-03-03T16:30:15.0000000+00:00", await select.ExecuteScalarAsync());
    }

    [Fact]
    public async Task ExistingRules_SurviveTheUpdate()
    {
        Guid account = Guid.NewGuid(), folder = Guid.NewGuid();
        await using (var connection = _db.CreateConnection())
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            var before = typeof(MailDbContext).Assembly.GetManifestResourceNames().Where(n => n.EndsWith(".sql")).Order(StringComparer.Ordinal).Take(16);
            foreach (var name in before)
            {
                command.CommandText = await ScriptAsync(name);
                await command.ExecuteNonQueryAsync();
            }
            command.CommandText = $"""
                INSERT INTO accounts (id, display_name, email_address, imap_host, imap_port, imap_security, imap_username,
                    smtp_host, smtp_port, smtp_security, smtp_username, is_enabled, sort_order)
                VALUES ('{account}', '', '', '', 1, 0, '', '', 1, 0, '', 1, 0);
                INSERT INTO folders (id, account_id, imap_full_name, display_name) VALUES ('{folder}', '{account}', 'F', 'F');
                INSERT INTO mail_rules VALUES ('{Guid.NewGuid()}', '{account}', 's', NULL, '{folder}', 4);
                PRAGMA user_version = 16;
                """;
            await command.ExecuteNonQueryAsync();
        }
        await _db.MigrateAsync();

        var rule = Assert.Single(await new MailRuleRepository(_db).GetByAccountAsync(account, default));
        Assert.Equal(("s", null, folder, 4, false), (rule.SenderContains, rule.SubjectContains, rule.TargetFolderId, rule.SortOrder, rule.MarkRead));
    }

    [Fact]
    public async Task Search_CanBeNarrowedDown()
    {
        await _db.MigrateAsync();
        var (a, b) = (await AddAccountAsync(), await AddAccountAsync());
        await AddAsync(a, "report 1", "2026-03-04T09:30:00+09:00", "taro_1@x", hasAttachments: true);
        await AddAsync(a, "report 2", "2026-03-05T09:30:00+09:00", "taroX1@x");
        await AddAsync(b, "report 3", "2026-03-06T09:30:00+09:00", "hanako@x");
        await AddAsync(b, "other 4", "2026-03-07T09:30:00+09:00", "hanako@x");

        async Task<string> FindAsync(string query, SearchFilter? filter) => string.Join(
            " ", (await new FtsSearchIndex(_db).SearchAsync(query, filter, 10, default)).Select(r => r.Message.Subject[^1]));

        Assert.Equal("3 2 1", await FindAsync("report", null));
        Assert.Equal("", await FindAsync("", null));
        Assert.Equal("2 1", await FindAsync("", new SearchFilter { AccountId = a.AccountId }));
        Assert.Equal("4 3", await FindAsync(" ", new SearchFilter { FolderId = b.Id }));
        Assert.Equal("3", await FindAsync("report", new SearchFilter { Sender = "HANA" }));
        Assert.Equal("1", await FindAsync("", new SearchFilter { Sender = "o_1" }));
        Assert.Equal("1", await FindAsync("report", new SearchFilter { WithAttachments = true }));
        Assert.Equal("3 2", await FindAsync("", new SearchFilter
        {
            From = DateTimeOffset.Parse("2026-03-05T09:30:00+09:00"), Before = DateTimeOffset.Parse("2026-03-07T09:30:00+09:00"),
        }));
    }

    private static async Task<string> ScriptAsync(string name)
    {
        var assembly = typeof(MailDbContext).Assembly;
        using var reader = new StreamReader(
            assembly.GetManifestResourceStream(assembly.GetManifestResourceNames().Single(n => n.EndsWith(name)))!);
        return await reader.ReadToEndAsync();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_path);
    }
}

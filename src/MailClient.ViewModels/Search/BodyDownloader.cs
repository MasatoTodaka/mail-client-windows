using System.Collections.Concurrent;
using MailClient.Core;
using MailClient.Core.Abstractions;
using MailClient.Core.Models;
using MailClient.ViewModels.Shell;

namespace MailClient.ViewModels.Search;

// Loads the text of messages that haven't been opened yet, a little at a time, so that a search
// finds them. Attachments and pictures are left for when the message is opened.
public sealed class BodyDownloader : IMessageTextSource
{
    private const int MaxFailures = 3; // in a row

    private readonly IMessageStore _messageStore;
    private readonly IFolderStore _folderStore;
    private readonly IAccountStore _accountStore;
    private readonly ICredentialStore _credentialStore;
    private readonly ISettingsStore _settingsStore;
    private readonly Func<IImapAccountClient> _imapClientFactory;
    private readonly AppDataPaths _appDataPaths;
    private readonly BodyIndexer _bodyIndexer;
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _gates = new();
    private readonly ConcurrentDictionary<Guid, bool> _waiting = new(); // accounts with another run to come
    private readonly ConcurrentDictionary<Guid, bool> _failed = new(); // messages not to try again until the next start

    public BodyDownloader(
        IMessageStore messageStore, IFolderStore folderStore, IAccountStore accountStore, ICredentialStore credentialStore,
        ISettingsStore settingsStore, IMailSyncService syncService, Func<IImapAccountClient> imapClientFactory,
        AppDataPaths appDataPaths, BodyIndexer bodyIndexer)
    {
        _messageStore = messageStore;
        _folderStore = folderStore;
        _accountStore = accountStore;
        _credentialStore = credentialStore;
        _settingsStore = settingsStore;
        _imapClientFactory = imapClientFactory;
        _appDataPaths = appDataPaths;
        _bodyIndexer = bodyIndexer;
        syncService.FolderSynced += (_, e) => _ = Task.Run(() => OnFolderSyncedAsync(e.FolderId));
    }

    // Leaves the connection to what the user is doing.
    public TimeSpan Pause { get; init; } = TimeSpan.FromMilliseconds(300);

    // Set by the app: whether the connection is one that is paid for by volume.
    public Func<bool> IsMetered { get; set; } = () => false;

    private async Task OnFolderSyncedAsync(Guid folderId)
    {
        try
        {
            if (await _folderStore.GetByIdAsync(folderId, CancellationToken.None) is { } folder)
                await RunAsync(folder.AccountId, CancellationToken.None);
        }
        catch
        {
            // Goes on after the next sync.
        }
    }

    public async Task RunAsync(Guid accountId, CancellationToken ct)
    {
        if (!_waiting.TryAdd(accountId, true))
            return; // the run about to start covers this

        var gate = _gates.GetOrAdd(accountId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            _waiting.TryRemove(accountId, out _);
            await DownloadAllAsync(accountId, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<bool> IsAllowedAsync(CancellationToken ct) =>
        !IsMetered() && await _settingsStore.GetDownloadBodiesEnabledAsync(ct);

    private async Task DownloadAllAsync(Guid accountId, CancellationToken ct)
    {
        if (!await IsAllowedAsync(ct))
            return;

        var ids = new Queue<Guid>((await _messageStore.GetIdsWithoutBodyAsync(accountId, ct)).Where(id => !_failed.ContainsKey(id)));
        var failures = 0;
        while (ids.Count > 0 && failures < MaxFailures)
        {
            if (await _accountStore.GetByIdAsync(accountId, ct) is not { } account || _credentialStore.GetImapPassword(accountId) is not { } password)
                return;

            using var client = _imapClientFactory();
            await client.ConnectAsync(account, password, ct);
            while (ids.TryDequeue(out var id))
            {
                if (!await IsAllowedAsync(ct))
                    return;

                try
                {
                    await DownloadAsync(client, id, ct);
                    failures = 0;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The message or the connection? Either way, go on with the next message on a new one.
                    _failed[id] = true;
                    failures++;
                    break;
                }
                await Task.Delay(Pause, ct);
            }
        }

        // Rather the connection, then.
        if (failures >= MaxFailures)
            _failed.Clear();
    }

    private readonly SemaphoreSlim _singleDownload = new(1, 1);

    public async Task<string?> GetTextAsync(MailMessage message, bool download, CancellationToken ct)
    {
        try
        {
            var stored = await _messageStore.GetByIdAsync(message.Id, ct);
            if (stored is { IsBodyDownloaded: false } && download
                && await _accountStore.GetByIdAsync(message.AccountId, ct) is { } account
                && _credentialStore.GetImapPassword(account.Id) is { } password)
            {
                // One at a time: servers limit the connections, and mail can arrive by the dozen.
                await _singleDownload.WaitAsync(ct);
                try
                {
                    using var client = _imapClientFactory();
                    await client.ConnectAsync(account, password, ct);
                    await DownloadAsync(client, message.Id, ct);
                    await client.DisconnectAsync();
                }
                finally
                {
                    _singleDownload.Release();
                }
                stored = await _messageStore.GetByIdAsync(message.Id, ct);
            }
            return stored is { IsBodyDownloaded: true }
                ? BodyIndexer.ToSearchText(await BodyIndexer.ReadAsync(stored.BodyTextPath, ct), await BodyIndexer.ReadAsync(stored.BodyHtmlPath, ct))
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private async Task DownloadAsync(IImapAccountClient client, Guid id, CancellationToken ct)
    {
        // As it is now: it may have been opened, moved or deleted since the list was made.
        if (await _messageStore.GetByIdAsync(id, ct) is not { IsBodyDownloaded: false } message
            || await _folderStore.GetByIdAsync(message.ServerFolderId, ct) is not { ImapFullName: { } imapFullName })
            return;
        if (await client.FindUidAsync(imapFullName, message, ct) is not { } uid)
            return; // left to the sync

        var (text, html, _) = await client.FetchTextAsync(imapFullName, uid, ct);

        if (await _messageStore.GetByIdAsync(id, ct) is not { IsBodyDownloaded: false })
            return;
        var (textPath, htmlPath) = await BodyCache.WriteAsync(_appDataPaths, id, text, html, ct);
        if (await _messageStore.SetBodyAsync(id, textPath, htmlPath, SnippetBuilder.From(text, html), ct))
            await _bodyIndexer.IndexAsync(id, text, html);
        else
            BodyCache.Delete(textPath, htmlPath);
    }
}

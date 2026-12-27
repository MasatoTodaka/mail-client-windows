using CommunityToolkit.Mvvm.ComponentModel;

namespace MailClient.ViewModels.Compose;

// A file attached to the message being written. Ones carried over from a forwarded message are
// listed right away and downloaded in the background, so Path is null until that is done.
public sealed partial class ComposeAttachment(string fileName, string contentType) : ObservableObject
{
    public string FileName { get; } = fileName;
    public string ContentType { get; } = contentType;
    public string? Path { get; set; }

    [ObservableProperty]
    private long _size;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _hasFailed;
}

using MailClient.Core.Text;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;

namespace MailClient.App.Views.Shell;

// Windows side of attachments: handing a downloaded file to its default app, or saving a copy.
public static class AttachmentFiles
{
    // false = Windows declined, e.g. an executable, which can only be saved.
    public static async Task<bool> OpenAsync(string path)
    {
        MarkAsFromInternet(path);
        var file = await StorageFile.GetFileFromPathAsync(path);
        return await Launcher.LaunchFileAsync(file);
    }

    public static async Task SaveCopyAsync(string path, XamlRoot xamlRoot)
    {
        MarkAsFromInternet(path);

        var fileName = Path.GetFileName(path);
        var extension = Path.GetExtension(fileName);
        // The picker throws on extensions it finds malformed; "." means "no particular type".
        if (extension.Length is < 2 or > 20 || !extension.Skip(1).All(char.IsAsciiLetterOrDigit))
            extension = ".";

        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.Downloads,
            SuggestedFileName = extension == "." ? fileName : Path.GetFileNameWithoutExtension(fileName),
        };
        picker.FileTypeChoices.Add("添付ファイル", new List<string> { extension });

        // Desktop apps have to tell the picker which window it belongs to.
        var windowId = xamlRoot.ContentIslandEnvironment.AppWindowId;
        WinRT.Interop.InitializeWithWindow.Initialize(picker, Win32Interop.GetWindowFromWindowId(windowId));

        var destination = await picker.PickSaveFileAsync();
        if (destination is not null)
            await Task.Run(() => File.Copy(path, destination.Path, overwrite: true)); // keeps the mark
    }

    public static async Task<string?> PickFolderAsync(XamlRoot xamlRoot)
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.Downloads };
        picker.FileTypeFilter.Add("*");
        var windowId = xamlRoot.ContentIslandEnvironment.AppWindowId;
        WinRT.Interop.InitializeWithWindow.Initialize(picker, Win32Interop.GetWindowFromWindowId(windowId));
        return (await picker.PickSingleFolderAsync())?.Path;
    }

    // Nobody confirms each name here, so files already in the folder are never replaced.
    public static Task SaveIntoAsync(string path, string folder) => Task.Run(() =>
    {
        MarkAsFromInternet(path);
        File.Copy(path, SafeFileName.UniquePath(folder, Path.GetFileName(path)), overwrite: false); // keeps the mark
    });

    public static async Task<IReadOnlyList<string>> PickAsync(WindowId windowId)
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, Win32Interop.GetWindowFromWindowId(windowId));
        return (await picker.PickMultipleFilesAsync()).Select(file => file.Path).ToList();
    }

    public static string RemoveLabel(string fileName) => $"{fileName} を添付から外す";

    public static string Describe(string fileName, long size) => $"{fileName}（{FormatSize(size)}）";

    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0} KB",
        _ => $"{bytes / (1024.0 * 1024.0):0.0} MB",
    };

    // The same "came from the internet" mark browsers set, so SmartScreen and Office's Protected
    // View treat mail attachments with the usual caution.
    private static void MarkAsFromInternet(string path)
    {
        try
        {
            File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
        }
        catch
        {
            // Not an NTFS volume, or the file is open elsewhere (and so already marked).
        }
    }
}

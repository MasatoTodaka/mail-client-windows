using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace MailClient.App.Views.Shell;

// A file's name behind a small tile in the color its type is known by.
public sealed partial class FileNameView : UserControl
{
    public static readonly DependencyProperty FileNameProperty = DependencyProperty.Register(
        nameof(FileName), typeof(string), typeof(FileNameView),
        new PropertyMetadata(string.Empty, (d, _) => ((FileNameView)d).Update()));

    public string FileName
    {
        get => (string)GetValue(FileNameProperty);
        set => SetValue(FileNameProperty, value);
    }

    public FileNameView() => InitializeComponent();

    private void Update()
    {
        var extension = Path.GetExtension(FileName);
        // Something like "v1.2 final draft" has no real extension; keep it all in the stem.
        if (extension.Length > 8 || extension.Length == FileName.Length)
            extension = string.Empty;
        Stem.Text = FileName[..^extension.Length];
        Extension.Text = extension;

        var (letters, glyph, color) = Describe(extension.ToLowerInvariant());
        Letters.Text = letters;
        Letters.FontSize = letters.Length > 1 ? 9 : 13;
        Icon.Glyph = glyph;
        Tile.Background = new SolidColorBrush(color);
    }

    private static (string Letters, string Glyph, Color Color) Describe(string extension) => extension switch
    {
        ".pdf" => ("PDF", "", Rgb(0xC42B2F)),
        ".doc" or ".docx" or ".docm" or ".rtf" => ("W", "", Rgb(0x185ABD)),
        ".xls" or ".xlsx" or ".xlsm" or ".csv" => ("X", "", Rgb(0x107C41)),
        ".ppt" or ".pptx" or ".pptm" => ("P", "", Rgb(0xC43E1C)),
        ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp" or ".heic" or ".svg" or ".tif" or ".tiff"
            => ("", "\uE8B9", Rgb(0x7A4FB5)),
        ".zip" or ".7z" or ".rar" or ".gz" or ".tar" or ".lzh" => ("", "\uF012", Rgb(0x7D5F1A)),
        ".eml" or ".msg" => ("", "\uE715", Rgb(0x2F5DE0)),
        ".ics" => ("", "\uE787", Rgb(0x2F5DE0)),
        ".mp4" or ".mov" or ".avi" or ".wmv" or ".mkv" => ("", "\uE714", Rgb(0xA6337F)),
        ".mp3" or ".wav" or ".m4a" or ".flac" => ("", "\uE8D6", Rgb(0xA6337F)),
        _ => ("", "\uE8A5", Rgb(0x6B645A)),
    };

    private static Color Rgb(int value) =>
        Color.FromArgb(255, (byte)(value >> 16), (byte)(value >> 8), (byte)value);
}

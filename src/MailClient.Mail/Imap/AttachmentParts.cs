using MailClient.Core.Models;
using MailClient.Core.Text;
using MailKit;

namespace MailClient.Mail.Imap;

// Picks the parts of a message's BODYSTRUCTURE that a user would call attachments.
internal static class AttachmentParts
{
    public static IEnumerable<BodyPartBasic> Find(BodyPart? body) => Find(body, insideRelated: false);

    private static IEnumerable<BodyPartBasic> Find(BodyPart? part, bool insideRelated)
    {
        if (part is BodyPartMultipart multipart)
        {
            var related = insideRelated || multipart.ContentType.IsMimeType("multipart", "related");
            return multipart.BodyParts.SelectMany(child => Find(child, related));
        }

        return part is BodyPartBasic basic && IsAttachment(basic, insideRelated) ? [basic] : [];
    }

    // Any type, not just image/*: some senders label embedded pictures application/octet-stream.
    public static BodyPartBasic? FindByContentId(BodyPart? body, string contentId) => body switch
    {
        BodyPartMultipart multipart => multipart.BodyParts
            .Select(child => FindByContentId(child, contentId)).FirstOrDefault(found => found is not null),
        BodyPartBasic basic when string.Equals(
            basic.ContentId?.Trim().Trim('<', '>'), contentId, StringComparison.OrdinalIgnoreCase) => basic,
        _ => null,
    };

    private static bool IsAttachment(BodyPartBasic part, bool insideRelated)
    {
        if (part.IsAttachment)
            return true;

        // Pictures the HTML body itself refers to (signature logos and the like).
        if (insideRelated && IsImage(part) && !string.IsNullOrEmpty(part.ContentId))
            return false;

        // "Content-Disposition: attachment" is optional: Apple Mail, for one, sends PDFs as inline.
        if (!string.IsNullOrEmpty(part.FileName) || part is BodyPartMessage)
            return true;

        // Unnamed text is the message body; other unnamed message/* parts are delivery reports.
        return !part.ContentType.IsMimeType("text", "*") && !part.ContentType.IsMimeType("message", "*");
    }

    // Some senders label pictures application/octet-stream; the file name still tells.
    private static bool IsImage(BodyPartBasic part) =>
        part.ContentType.IsMimeType("image", "*")
        || (part.ContentType.IsMimeType("application", "octet-stream")
            && !string.IsNullOrEmpty(part.FileName)
            && MimeKit.MimeTypes.GetMimeType(part.FileName).StartsWith("image/", StringComparison.Ordinal));

    public static MailAttachment ToModel(BodyPartBasic part, Guid messageId) => new()
    {
        Id = Guid.NewGuid(),
        MessageId = messageId,
        FileName = string.IsNullOrWhiteSpace(part.FileName) ? DefaultName(part) : MojibakeFixer.Fix(part.FileName),
        ContentType = part.ContentType.MimeType,
        Size = DecodedSize(part),
        PartSpecifier = part.PartSpecifier,
    };

    private static string DefaultName(BodyPartBasic part)
    {
        if (part is BodyPartMessage message)
            return (string.IsNullOrWhiteSpace(message.Envelope?.Subject) ? "message" : MojibakeFixer.Fix(message.Envelope.Subject)) + ".eml";

        return MimeKit.MimeTypes.TryGetExtension(part.ContentType.MimeType, out var extension)
            ? "attachment" + extension
            : "attachment";
    }

    // The server reports the encoded size. Base64 is normally 76-character lines plus CRLF, each
    // carrying 57 bytes, which is close enough for display.
    private static int DecodedSize(BodyPartBasic part) =>
        string.Equals(part.ContentTransferEncoding, "base64", StringComparison.OrdinalIgnoreCase)
            ? (int)(part.Octets * 57L / 78)
            : (int)Math.Min(part.Octets, int.MaxValue);
}

namespace MailClient.Core.Models;

// Text the user writes often, to be put into a message.
public sealed record MessageTemplate(Guid Id, string Name, string Text);

namespace MailClient.Core.Abstractions;

// JSON payload shape stored in OutboxAction.PayloadJson for SendMessage actions: the on-disk
// path of the fully-formed .eml (RFC 5322) file to hand to ISmtpSender, and the local id of the
// message it answers, if any.
public sealed record OutboxSendPayload(string EmlFilePath, Guid? AnswersMessageId = null);

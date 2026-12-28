-- See MailMessage.Unsubscribe. NULL = not known: loaded by an earlier version.
ALTER TABLE messages ADD COLUMN unsubscribe TEXT NULL;

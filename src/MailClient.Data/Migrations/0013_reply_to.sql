-- ';'-joined like the other address lists. NULL = not known: loaded by an earlier version.
ALTER TABLE messages ADD COLUMN reply_to TEXT NULL;

ALTER TABLE drafts ADD COLUMN bcc_text TEXT NOT NULL DEFAULT '';

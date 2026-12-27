-- Set on a queued message the server has turned down: sending it again unchanged is pointless, so it
-- waits for the user.
ALTER TABLE outbox_actions ADD COLUMN is_blocked INTEGER NOT NULL DEFAULT 0;

ALTER TABLE accounts ADD COLUMN signature TEXT NULL;

CREATE TABLE drafts (
    id TEXT PRIMARY KEY,
    account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
    to_text TEXT NOT NULL,
    cc_text TEXT NOT NULL,
    subject TEXT NOT NULL,
    body TEXT NOT NULL,
    attachments_json TEXT NOT NULL,
    answers_message_id TEXT NULL,
    in_reply_to TEXT NULL,
    references_header TEXT NULL,
    updated_at TEXT NOT NULL
);

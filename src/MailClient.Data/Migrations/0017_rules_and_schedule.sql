-- SQLite can't make a column nullable afterwards: a rule may now do without a folder to move to.
CREATE TABLE mail_rules_new (
    id TEXT PRIMARY KEY,
    account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
    sender_contains TEXT NULL,
    recipient_contains TEXT NULL,
    subject_contains TEXT NULL,
    body_contains TEXT NULL,
    target_folder_id TEXT NULL REFERENCES folders(id) ON DELETE CASCADE,
    mark_read INTEGER NOT NULL DEFAULT 0,
    mark_flagged INTEGER NOT NULL DEFAULT 0,
    sort_order INTEGER NOT NULL DEFAULT 0
);
INSERT INTO mail_rules_new (id, account_id, sender_contains, subject_contains, target_folder_id, sort_order)
SELECT id, account_id, sender_contains, subject_contains, target_folder_id, sort_order FROM mail_rules;
DROP TABLE mail_rules;
ALTER TABLE mail_rules_new RENAME TO mail_rules;
CREATE INDEX idx_mail_rules_account ON mail_rules(account_id);

-- not_before is a time chosen by the user, not just the moment to change one's mind.
ALTER TABLE outbox_actions ADD COLUMN is_scheduled INTEGER NOT NULL DEFAULT 0;

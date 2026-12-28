-- Deleted for good by the user, but not on the server yet. Kept until then, for the Outbox to find it
-- there and for syncs not to bring it back; hidden everywhere.
ALTER TABLE messages ADD COLUMN is_deleted INTEGER NOT NULL DEFAULT 0;

-- A message can be taken back until then.
ALTER TABLE outbox_actions ADD COLUMN not_before TEXT NULL;

-- Whether the attachments table has been filled in for a message. Distinguishes "has none" from
-- "opened before attachments were supported", which still has to be looked up on the server.
ALTER TABLE messages ADD COLUMN attachments_listed INTEGER NOT NULL DEFAULT 0;

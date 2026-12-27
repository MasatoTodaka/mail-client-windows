-- Where a message is on the server while that differs from folder_id, i.e. from the moment the user
-- moves it until the server has done so. NULL = in folder_id. uid always belongs to this location.
ALTER TABLE messages ADD COLUMN server_folder_id TEXT NULL REFERENCES folders(id) ON DELETE CASCADE;

DROP INDEX idx_messages_folder_uid;
CREATE UNIQUE INDEX idx_messages_server_location ON messages(COALESCE(server_folder_id, folder_id), uid);

-- Moves still queued at the time of the upgrade (4 = OutboxActionType.Move): their payload says
-- where the message was. OR IGNORE: that place may already be taken by a duplicate.
UPDATE OR IGNORE messages SET server_folder_id = (
    SELECT f.id FROM outbox_actions o JOIN folders f ON f.id = json_extract(o.payload_json, '$.FolderId')
    WHERE o.message_id = messages.id AND o.type = 4 ORDER BY o.created_at LIMIT 1)
WHERE id IN (SELECT message_id FROM outbox_actions WHERE type = 4);

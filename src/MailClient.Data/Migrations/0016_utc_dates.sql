-- Messages are put in order by this text, which only works if all of them are in the same time zone.
UPDATE messages SET date = strftime('%Y-%m-%dT%H:%M:%S', date) || '.0000000+00:00'
WHERE date NOT LIKE '%+00:00' AND strftime('%s', date) IS NOT NULL;

-- For the inboxes of all accounts together.
CREATE INDEX IF NOT EXISTS idx_messages_date ON messages(date);

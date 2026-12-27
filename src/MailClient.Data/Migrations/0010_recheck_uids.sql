-- Earlier versions kept a message's old UID after a move, where it may belong to another message.
-- 0 = not known, which makes the next sync of each folder check every UID against the server once.
UPDATE folders SET uid_validity = 0;

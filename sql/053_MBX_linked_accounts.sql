-- 053: one mailbox for every company account of the same person (John 2026-11-30).
--
-- A person can hold several Users rows (one per company) with the same email. When those
-- companies are in the same network (share an AccessTree treeID), the mailbox shows each
-- account's mail in its own company folder under Inbox / Sent / Archived, plus an
-- "All companies" view of them combined. Opening a message switches the session to the
-- account the message belongs to, so everything done inside it runs as that UID.
--
-- The set is always computed from the account the person LOGGED IN as (the token's
-- "root" claim), never from an account they switched to, so switching can't chain into
-- a wider set.
--
-- Run on QA, then PROD, BEFORE the CMSMailbox build that calls it.

-- Every active account with the caller's email whose company shares a network (AccessTree
-- treeID) with the caller's company, plus the caller's own account.
CREATE OR ALTER FUNCTION dbo.MBX_LinkedAccounts(@UID INT)
RETURNS TABLE
AS RETURN
	SELECT me.UID, me.CID, c.Company
	FROM Users me
	LEFT JOIN Companies c ON c.CID = me.CID
	WHERE me.UID = @UID

	UNION

	SELECT u.UID, u.CID, c.Company
	FROM Users me
	JOIN Users u ON u.Email = me.Email AND u.UID <> me.UID AND u.Active = 1
	LEFT JOIN Companies c ON c.CID = u.CID
	WHERE me.UID = @UID
	  AND me.Active = 1
	  AND LTRIM(RTRIM(ISNULL(me.Email, ''))) <> ''
	  AND EXISTS (
		SELECT 1
		FROM AccessTree a
		JOIN AccessTree b ON b.treeID = a.treeID
		WHERE a.CID = me.CID AND b.CID = u.CID)
GO

-- The company folders for the mailbox: the caller's own account always, plus each linked
-- account that has any mail (received or sent), so a management user's many privilege-less
-- toggle accounts don't each get an empty folder. Unread = Inbox messages not yet opened.
CREATE OR ALTER PROCEDURE dbo.MBX_GetLinkedAccounts
	@UID INT
AS
BEGIN
	SET ARITHABORT ON
	SET NOCOUNT ON

	SELECT
		la.UID,
		la.CID,
		ISNULL(la.Company, '') AS Company,
		(SELECT COUNT(*)
		 FROM MBX_Recipient r
		 JOIN MBX_Message m ON m.MessageID = r.MessageID AND m.IsDeleted = 0
		 WHERE r.ToUID = la.UID AND r.IsArchived = 0 AND r.DTViewed IS NULL) AS Unread
	FROM dbo.MBX_LinkedAccounts(@UID) la
	WHERE la.UID = @UID
	   OR EXISTS (SELECT 1 FROM MBX_Recipient r WHERE r.ToUID = la.UID)
	   OR EXISTS (SELECT 1 FROM MBX_Message m WHERE m.FromUID = la.UID AND m.IsDeleted = 0)
	ORDER BY ISNULL(la.Company, '')
END
GO

-- Proof (run after, on the same DB):
-- SELECT OBJECT_ID('dbo.MBX_LinkedAccounts') AS fn, OBJECT_ID('dbo.MBX_GetLinkedAccounts') AS proc
-- EXEC dbo.MBX_GetLinkedAccounts <a UID with accounts in two companies>

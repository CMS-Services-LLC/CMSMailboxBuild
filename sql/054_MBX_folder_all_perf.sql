-- 054: faster mailbox lists, especially "All companies" (John 2026-11-30: still slow after 469a24e).
--
-- 1. Indexes. MBX_Recipient, MBX_Message and MBX_MessageItem had only their clustered primary
--    keys, so every lookup by recipient (ToUID), sender (FromUID), message (MessageID) or reply
--    chain (ReplyToMessageID) scanned the whole table, and MBX_GetFolder does those per listed
--    message (item count, item labels, task state). Additive; no results change.
--
-- 2. MBX_GetFolderAll: the All companies list in ONE call instead of one MBX_GetFolder per
--    company account. Same columns as MBX_GetFolder plus AccountUID / AccountCompany. The
--    "shared with you" branch runs once, for the session account (MBX_AssigneeShareRowAccess
--    already matches shares by email, so running it per company only repeated the same work).
--    A message that reached more than one of the person's accounts is listed once, under the
--    session's own account when it is one of them, else the first account in UID order.
--
-- @UID = the session's account, @Root = the account the person logged in as (the token's
-- "root" claim). The linked set is computed from @Root, as everywhere else in sql/053.
-- CMSMailbox falls back to its per-account calls until this proc exists, so the app can ship
-- before or after this script. Run on QA, then PROD.

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MBX_Recipient_ToUID' AND object_id = OBJECT_ID('dbo.MBX_Recipient'))
	CREATE NONCLUSTERED INDEX IX_MBX_Recipient_ToUID ON dbo.MBX_Recipient (ToUID, IsArchived) INCLUDE (MessageID, DTViewed)
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MBX_Recipient_MessageID' AND object_id = OBJECT_ID('dbo.MBX_Recipient'))
	CREATE NONCLUSTERED INDEX IX_MBX_Recipient_MessageID ON dbo.MBX_Recipient (MessageID) INCLUDE (ToUID, IsArchived, DTViewed)
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MBX_Message_FromUID' AND object_id = OBJECT_ID('dbo.MBX_Message'))
	CREATE NONCLUSTERED INDEX IX_MBX_Message_FromUID ON dbo.MBX_Message (FromUID, IsDeleted) INCLUDE (DTCreated)
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MBX_Message_ReplyTo' AND object_id = OBJECT_ID('dbo.MBX_Message'))
	CREATE NONCLUSTERED INDEX IX_MBX_Message_ReplyTo ON dbo.MBX_Message (ReplyToMessageID)
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_MBX_MessageItem_MessageID' AND object_id = OBJECT_ID('dbo.MBX_MessageItem'))
	CREATE NONCLUSTERED INDEX IX_MBX_MessageItem_MessageID ON dbo.MBX_MessageItem (MessageID) INCLUDE (ItemLabel)
GO

CREATE OR ALTER PROCEDURE dbo.MBX_GetFolderAll
	@UID INT,
	@Root INT,
	@Folder VARCHAR(20)
AS
BEGIN
	SET ARITHABORT ON
	SET NOCOUNT ON

	IF @Folder NOT IN ('inbox', 'archived', 'sent') RETURN

	-- The person's company accounts that have any mail, plus the session's own.
	DECLARE @acc TABLE (UID INT PRIMARY KEY, Company VARCHAR(300), Ord INT)
	INSERT INTO @acc (UID, Company, Ord)
	SELECT la.UID, ISNULL(la.Company, ''), CASE WHEN la.UID = @UID THEN 0 ELSE 1 END
	FROM dbo.MBX_LinkedAccounts(@Root) la
	WHERE la.UID = @UID
	   OR EXISTS (SELECT 1 FROM MBX_Recipient r WHERE r.ToUID = la.UID)
	   OR EXISTS (SELECT 1 FROM MBX_Message m WHERE m.FromUID = la.UID AND m.IsDeleted = 0)

	-- The session account must be one of the login account's linked accounts.
	IF NOT EXISTS (SELECT 1 FROM @acc WHERE UID = @UID) RETURN

	DECLARE @rows TABLE (MessageID INT, AccountUID INT, Ord INT, DTViewed DATETIME, IsArchived BIT, IsShared BIT)

	IF @Folder IN ('inbox', 'archived')
	BEGIN
		INSERT INTO @rows
		SELECT r.MessageID, r.ToUID, a.Ord, r.DTViewed, r.IsArchived, 0
		FROM MBX_Recipient r
		JOIN @acc a ON a.UID = r.ToUID
		JOIN MBX_Message m ON m.MessageID = r.MessageID AND m.IsDeleted = 0
		WHERE r.IsArchived = CASE WHEN @Folder = 'archived' THEN 1 ELSE 0 END
	END

	IF @Folder = 'inbox'
	BEGIN
		-- sql/028 shared-with-you, once: not addressed to any of the person's accounts.
		INSERT INTO @rows
		SELECT m.MessageID, @UID, 0, GETDATE(), 0, 1
		FROM MBX_Message m
		WHERE m.IsDeleted = 0
		  AND NOT EXISTS (SELECT 1 FROM MBX_Recipient r2 JOIN @acc a2 ON a2.UID = r2.ToUID WHERE r2.MessageID = m.MessageID)
		  AND EXISTS (
			SELECT 1 FROM MBX_MessageItem mi
			JOIN MBX_Task t ON t.MessageItemID = mi.MessageItemID
			JOIN MBX_TaskShare sh ON sh.TaskID = t.TaskID AND sh.Active = 1 AND sh.Side = 'assignee'
			WHERE mi.MessageID = m.MessageID AND dbo.MBX_AssigneeShareAccess(t.TaskID, @UID) IS NOT NULL)
	END

	IF @Folder = 'sent'
	BEGIN
		INSERT INTO @rows
		SELECT m.MessageID, m.FromUID, a.Ord, NULL, 0, 0
		FROM MBX_Message m
		JOIN @acc a ON a.UID = m.FromUID
		WHERE m.IsDeleted = 0
	END

	;WITH pick AS (
		SELECT *, ROW_NUMBER() OVER (PARTITION BY MessageID ORDER BY Ord, AccountUID) AS rn
		FROM @rows
	)
	SELECT
		m.MessageID,
		m.Subject,
		LEFT(ISNULL(m.Body, ''), 200) AS Preview,
		m.DTCreated,
		p.DTViewed,
		p.IsArchived,
		u.Fname + ' ' + u.Lname AS FromName,
		c.Company AS FromCompany,
		(SELECT COUNT(*) FROM MBX_MessageItem mi WHERE mi.MessageID = m.MessageID) AS ItemCount,
		(SELECT COUNT(*) FROM MBX_Attachment att WHERE att.MessageID = m.MessageID) AS AttachmentCount,
		CASE WHEN @Folder = 'sent' THEN dbo.MBX_ToNames(m.MessageID) ELSE CAST(NULL AS NVARCHAR(MAX)) END AS ToNames,
		ts.TaskState,
		(SELECT STRING_AGG(CAST(mi.ItemLabel AS NVARCHAR(MAX)), ' | ') FROM MBX_MessageItem mi WHERE mi.MessageID = m.MessageID) AS ItemLabels,
		p.IsShared,
		p.AccountUID,
		a.Company AS AccountCompany
	FROM pick p
	JOIN @acc a ON a.UID = p.AccountUID
	JOIN MBX_Message m ON m.MessageID = p.MessageID
	JOIN Users u ON u.UID = m.FromUID
	JOIN Companies c ON c.CID = m.FromCID
	OUTER APPLY dbo.MBX_MessageTaskState(m.MessageID) ts
	WHERE p.rn = 1
	ORDER BY m.DTCreated DESC
END
GO

-- Proof (run after, on the same DB; save to SharedSQLWithClaude\Proof\054 proof QA.rpt):
-- SELECT DB_NAME() AS db, OBJECT_ID('dbo.MBX_GetFolderAll') AS proc_id;
-- SELECT name FROM sys.indexes WHERE name IN ('IX_MBX_Recipient_ToUID','IX_MBX_Recipient_MessageID','IX_MBX_Message_FromUID','IX_MBX_Message_ReplyTo','IX_MBX_MessageItem_MessageID');
-- SET STATISTICS TIME ON; EXEC dbo.MBX_GetFolderAll @UID = <your uid>, @Root = <your uid>, @Folder = 'inbox'; SET STATISTICS TIME OFF;

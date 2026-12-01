/*
	056_MBX_message_email_note.sql  (2026-12-01, John)

	The optional "Include a message in the email" text a sender adds to a secure email (shown in
	the notification email itself) is now kept with the message, so the mailbox can show it on
	that message too.

	   - MBX_MessageEmailNote: one row per message that had one (MessageID is the key)
	   - MBX_SetMessageEmailNote: saves it; only the message's own sender, only once, blank ignored
	   - MBX_GetMessageEmailNotes: the notes for a list of message ids. Called only by CMSMailbox's
	     ComposeController.Thread with the ids MBX_GetThread already returned to the caller
	     (MBX_GetThread does the access check), so it adds no access of its own.

	Writers: CMS MailboxShareController (Send via Secure Email, Assign Tasks) and CMSMailbox
	ComposeController / InboxController (New Message, Forward, Reply). Both apps run without this
	script (the save is skipped, nothing is shown). New objects only; nothing existing changes.
	Run on QA, then PROD with the publish.
*/

IF OBJECT_ID('dbo.MBX_MessageEmailNote', 'U') IS NULL
BEGIN
	CREATE TABLE [dbo].[MBX_MessageEmailNote](
		[MessageID] [int] NOT NULL,
		[Note] [nvarchar](1000) NOT NULL,
		[UID] [int] NOT NULL,
		[DTCreated] [datetime] NOT NULL CONSTRAINT [DF_MBX_MessageEmailNote_DTCreated] DEFAULT (getdate()),
		CONSTRAINT [PK_MBX_MessageEmailNote] PRIMARY KEY CLUSTERED ([MessageID] ASC),
		CONSTRAINT [FK_MBX_MessageEmailNote_Message] FOREIGN KEY ([MessageID]) REFERENCES [dbo].[MBX_Message] ([MessageID])
	)
END
GO

CREATE OR ALTER PROCEDURE [dbo].[MBX_SetMessageEmailNote]
	@UID INT,
	@MessageID INT,
	@Note NVARCHAR(1000)
AS
BEGIN
	SET ARITHABORT ON
	SET NOCOUNT ON

	SET @Note = LTRIM(RTRIM(ISNULL(@Note, '')))
	IF @Note = '' RETURN

	IF NOT EXISTS (SELECT 1 FROM MBX_Message WHERE MessageID = @MessageID AND FromUID = @UID)
	BEGIN
		SELECT 'not_found' AS err
		RETURN
	END

	IF NOT EXISTS (SELECT 1 FROM MBX_MessageEmailNote WHERE MessageID = @MessageID)
		INSERT INTO MBX_MessageEmailNote (MessageID, Note, UID) VALUES (@MessageID, @Note, @UID)

	SELECT @MessageID AS MessageID
END
GO

CREATE OR ALTER PROCEDURE [dbo].[MBX_GetMessageEmailNotes]
	@UID INT,
	@MessageIDsCSV VARCHAR(MAX)
AS
BEGIN
	SET ARITHABORT ON
	SET NOCOUNT ON

	SELECT n.MessageID, n.Note
	FROM MBX_MessageEmailNote n
	JOIN (SELECT DISTINCT TRY_CAST(LTRIM(RTRIM(value)) AS INT) AS MessageID FROM STRING_SPLIT(ISNULL(@MessageIDsCSV, ''), ',')) ids
		ON ids.MessageID = n.MessageID
END
GO

-- Check (QA):
-- select object_id('dbo.MBX_MessageEmailNote'), object_id('dbo.MBX_SetMessageEmailNote'), object_id('dbo.MBX_GetMessageEmailNotes')

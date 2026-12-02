/* 057_MBX_remind_review.sql  (John, 2026-12-02)

   Remind on a Pending Review task goes to the person who ASSIGNED the task (it's waiting for
   their review), unless the person clicking Remind is that assigner: then it goes to the
   assignee as before. Every other status still reminds the assignee.

   Who may click Remind:
     - anyone on the assigner side (owner or Manage share, dbo.MBX_IsTaskAssigner), as before
     - NEW: on a Pending Review task, the assignee side too (assignee or their Manage share,
       dbo.MBX_IsTaskAssignee), to nudge the assigner to review it
   Still: not on Completed / Cancelled, at most one reminder an hour per task.

   Result: adds RecipientEmail / RecipientActive / RecipientUID / RemindKind ('review' | 'task').
   AssigneeEmail / AssigneeActive are kept as aliases of the recipient so the CMS build that is
   live before this publish keeps sending to the right person.

   Changes only MBX_RemindTask (CREATE OR ALTER). Run on CMS_Qa, then CMS_Prod before the CMS
   publish that reads RemindKind. Re-export the database dump afterwards.
*/
CREATE OR ALTER PROCEDURE [dbo].[MBX_RemindTask]
	@UID INT,
	@TaskID INT
AS
BEGIN
	SET ARITHABORT ON
	SET NOCOUNT ON

	DECLARE @status VARCHAR(20) = dbo.MBX_TaskStatusText(@TaskID)
	DECLARE @assigner INT, @assignee INT
	SELECT @assigner = AssignedByUID, @assignee = AssignedToUID FROM MBX_Task WHERE TaskID = @TaskID

	DECLARE @isAssigner BIT = dbo.MBX_IsTaskAssigner(@TaskID, @UID)
	DECLARE @isAssignee BIT = dbo.MBX_IsTaskAssignee(@TaskID, @UID)

	IF @assigner IS NULL OR (@isAssigner = 0 AND NOT (@status = 'Pending Review' AND @isAssignee = 1))
	BEGIN
		SELECT 'not_found' AS err
		RETURN
	END

	IF @status IN ('Completed', 'Cancelled')
	BEGIN
		SELECT 'not_remindable' AS err
		RETURN
	END

	IF EXISTS (SELECT 1 FROM MBX_Task WHERE TaskID = @TaskID AND DTLastReminder > DATEADD(HOUR, -1, getdate()))
	BEGIN
		SELECT 'too_soon' AS err
		RETURN
	END

	-- Pending Review: remind the assigner, unless the assigner is the one clicking
	DECLARE @kind VARCHAR(10) = CASE WHEN @status = 'Pending Review' AND @UID <> @assigner THEN 'review' ELSE 'task' END
	DECLARE @to INT = CASE WHEN @kind = 'review' THEN @assigner ELSE @assignee END

	UPDATE MBX_Task SET DTLastReminder = getdate(), ReminderCount = ReminderCount + 1
	WHERE TaskID = @TaskID

	SELECT t.TaskID, mi.MessageID, mi.ItemLabel AS TaskName, t.DueDate,
		@kind AS RemindKind, @to AS RecipientUID,
		r.Email AS RecipientEmail, r.Active AS RecipientActive,
		r.Email AS AssigneeEmail, r.Active AS AssigneeActive,          -- legacy names (= recipient)
		me.Fname + ' ' + me.Lname AS SenderName, mc.Company AS SenderCompany
	FROM MBX_Task t
	JOIN MBX_MessageItem mi ON mi.MessageItemID = t.MessageItemID
	JOIN Users r ON r.UID = @to
	JOIN Users me ON me.UID = @UID
	LEFT JOIN Companies mc ON mc.CID = dbo.mycid(@UID)
	WHERE t.TaskID = @TaskID
END
GO

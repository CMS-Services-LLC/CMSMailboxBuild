/*
	055_MBX_task_shared_with.sql  (2026-12-01, John)

	A colleague a task was shared with can now see who else it is shared with (read only; they
	still can't share it themselves). Used by:
	   - CMSMailbox: the "Shared with you" banner on the message (TaskController task/{id}/shared-with)
	   - CMS: Assigned Tasks > "Shared with" on a shared row (MailboxShareController main/GetTaskSharedWith)

	MBX_GetTaskSharedWith returns the active shares on each side of the task that the caller can
	see: the side's owner (assigner / assignee), a Global Administrator of that side's company
	(sql/041), or anyone that side shared the task with. A colleague of the assignee never sees
	the assigner's company's share list, and the other way round, unless they hold a share there too.

	New object only; nothing existing changes. Run on QA, then PROD with the publish.
	Depends on: MBX_IsTaskOwner, MBX_IsTaskAssigneeOwner (028), MBX_IsTaskSideAdmin,
	MBX_TaskShareRowAccess, MBX_AssigneeShareRowAccess (041).
*/

CREATE OR ALTER PROCEDURE [dbo].[MBX_GetTaskSharedWith]
	@UID INT,
	@TaskID INT
AS
BEGIN
	SET ARITHABORT ON
	SET NOCOUNT ON

	DECLARE @SeeAssigner BIT = CASE WHEN dbo.MBX_IsTaskOwner(@TaskID, @UID) = 1
		OR dbo.MBX_IsTaskSideAdmin(@TaskID, @UID, 'assigner') = 1
		OR dbo.MBX_TaskShareRowAccess(@TaskID, @UID) IS NOT NULL THEN 1 ELSE 0 END

	DECLARE @SeeAssignee BIT = CASE WHEN dbo.MBX_IsTaskAssigneeOwner(@TaskID, @UID) = 1
		OR dbo.MBX_IsTaskSideAdmin(@TaskID, @UID, 'assignee') = 1
		OR dbo.MBX_AssigneeShareRowAccess(@TaskID, @UID) IS NOT NULL THEN 1 ELSE 0 END

	IF @SeeAssigner = 0 AND @SeeAssignee = 0
	BEGIN
		SELECT 'not_found' AS err
		RETURN
	END

	DECLARE @MyEmail VARCHAR(300) = (SELECT Email FROM Users WHERE UID = @UID)

	SELECT sh.Side, sh.UID, u.Fname + ' ' + u.Lname AS Name, c.Company, sh.Access,
		CAST(CASE WHEN sh.UID = @UID OR (ISNULL(u.Email, '') <> '' AND u.Email = @MyEmail) THEN 1 ELSE 0 END AS BIT) AS IsMe,
		gb.Fname + ' ' + gb.Lname AS SharedByName
	FROM MBX_TaskShare sh
	JOIN Users u ON u.UID = sh.UID AND u.Active = 1
	LEFT JOIN Companies c ON c.CID = dbo.mycid(sh.UID)
	LEFT JOIN Users gb ON gb.UID = sh.GrantedByUID
	WHERE sh.TaskID = @TaskID AND sh.Active = 1
	AND ((sh.Side = 'assigner' AND @SeeAssigner = 1) OR (sh.Side = 'assignee' AND @SeeAssignee = 1))
	ORDER BY sh.Side, u.Lname, u.Fname
END
GO

-- Check (QA): should list the shares; 'not_found' for someone with no access.
-- exec MBX_GetTaskSharedWith @UID = <a share recipient's UID>, @TaskID = <TaskID>

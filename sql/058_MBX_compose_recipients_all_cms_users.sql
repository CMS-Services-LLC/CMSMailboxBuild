/*
	058: a new secure message can go to ANYONE with an active CMS login in the sender's network
	(John, 2026-12-07: "Anyone who has access to CMS should also be able to receive a secure message").

	Before (sql/029): MBX_GetComposeRecipients = neousers(@UID). neousers ends with
	"where actions is not null or teamids is not null", so people with no security group and no
	team were never offered, and client companies looked missing from the New message picker.

	Now, the same network and the same one-row-per-real-person rule as neousers, without that filter:
	  - network: active users at every company (tier > 99) in an access tree the sender's company is in
	    (the same accesstree join neousers uses; nothing outside the sender's network is added);
	  - one row per real person: a client-company login whose email matches a Global Administrator /
	    3rd Party Documents account at the tree's tier-100 company is shown as that account (as before);
	  - active, not the sender.

	CMSMailbox calls this both to list recipients (GET /inbox/compose-recipients) and to check them
	on send (POST /inbox/compose), so the two stay in step. No app change is needed.
	Forward (own-company colleagues, sql/042) and Reply (the sender) are unchanged.

	Idempotent; safe to run more than once.
*/

SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO

CREATE OR ALTER PROCEDURE [dbo].[MBX_GetComposeRecipients]
	@UID INT
AS
BEGIN
	SET ARITHABORT ON
	SET NOCOUNT ON

	DECLARE @CID INT = dbo.mycid(@UID)

	;WITH people AS (
		SELECT DISTINCT d.UID, d.Email, du.treeid
		FROM ftnGetUserAndCompany() d
		JOIN accesstree du ON du.cid = d.cid AND du.tier > 99
		JOIN accesstree m ON m.treeid = du.treeid AND m.cid = @CID
		WHERE d.active = 1
	),
	mgt AS (
		SELECT DISTINCT u.UID, u.Email, au.treeid
		FROM ftnGetUserAndCompany() u
		JOIN NEO_SecurityGroupAssignments sga ON sga.uid = u.uid AND sga.active = 1
		JOIN vwSecurityGroups sg ON sg.GroupID = sga.GroupID AND sg.action IN ('Global Administrator', '3rd Party Documents')
		JOIN accesstree au ON au.cid = u.cid AND au.tier = 100
		WHERE u.active = 1
	),
	resolved AS (
		SELECT DISTINCT COALESCE(mg.UID, p.UID) AS UID
		FROM people p
		LEFT JOIN mgt mg ON mg.treeid = p.treeid AND mg.Email = p.Email
	)
	SELECT r.UID, ru.Fname + ' ' + ru.Lname AS Name, ru.Email, c.Company
	FROM resolved r
	JOIN Users ru ON ru.UID = r.UID AND ru.Active = 1
	LEFT JOIN Companies c ON c.CID = dbo.mycid(r.UID)
	WHERE r.UID <> @UID
	ORDER BY Name
END
GO

/* ---- Proof (run after the script; paste the result or drop it in SharedSQLWithClaude\Proof) ----
SELECT DB_NAME() AS db, OBJECT_ID('dbo.MBX_GetComposeRecipients') AS object_id,
       o.modify_date,
       CASE WHEN OBJECT_DEFINITION(o.object_id) LIKE '%058%' OR OBJECT_DEFINITION(o.object_id) LIKE '%resolved AS%' THEN 'new (058)' ELSE 'old' END AS version
FROM sys.objects o WHERE o.object_id = OBJECT_ID('dbo.MBX_GetComposeRecipients');
-- and a quick look: companies Ability Recovery's user 7672 can now write to (was 2 on QA)
-- EXEC dbo.MBX_GetComposeRecipients 7672;
*/

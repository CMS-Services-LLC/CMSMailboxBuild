using System;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CMSMailbox.Controllers
{
    // Task actions that apply to every task type. Currently just the optional review
    // step (sql/009): when tasks were sent with "Require my review", a finished task
    // shows Pending Review until its assigner marks it Completed here (from the Sent
    // folder). MBX_ReviewTask checks it's the task's own assigner, that review is
    // required and not yet done, and that the assignee has actually finished.
    public class TaskController : MailboxControllerBase
    {
        [HttpPost("item/{messageItemId:int}/task/review")]
        public IActionResult Review(int messageItemId)
        {
            int uid = CurrentUID();
            if (uid == 0) return Unauthorized();

            var dat = DB.GetDB("exec MBX_ReviewTask @uid, @messageItemId", uid, "{\"messageItemId\":" + messageItemId + "}");
            bool ok = dat.Rows.Count > 0 && !dat.Columns.Contains("err");

            DB.GetDB("exec MBX_LogAccess @messageItemId, @byUid, @result, @detail", uid,
                new JObject
                {
                    ["messageItemId"] = messageItemId,
                    ["byUid"] = uid,
                    ["result"] = ok ? "Served" : "Denied",
                    ["detail"] = ok ? "task marked completed (review)" : "task review refused: " + (dat.Columns.Contains("err") ? dat.Rows[0]["err"] : "no result")
                }.ToString());

            if (ok) return Ok();
            // sql/041: an exam with unreleased changes can't be completed yet (index.html says so)
            if (dat.Columns.Contains("err") && dat.Rows.Count > 0 && dat.Rows[0]["err"]?.ToString() == "unreleased") return Conflict();
            return NotFound();
        }

        // "Update an existing report" task (sql/048): the assignee (or a 'manage' colleague) says
        // the changes are made. MBX_CompleteDRUpdateTask checks it's an open DRUpdate task of theirs.
        // With "Require my review" it then reads Pending Review until the assigner marks it Completed.
        [HttpPost("item/{messageItemId:int}/task/done")]
        public IActionResult Done(int messageItemId)
        {
            int uid = CurrentUID();
            if (uid == 0) return Unauthorized();

            var dat = DB.GetDB("exec MBX_CompleteDRUpdateTask @uid, @messageItemId", uid,
                new JObject { ["messageItemId"] = messageItemId }.ToString());
            bool ok = dat.Rows.Count > 0 && !dat.Columns.Contains("err");

            DB.GetDB("exec MBX_LogAccess @messageItemId, @byUid, @result, @detail", uid,
                new JObject
                {
                    ["messageItemId"] = messageItemId,
                    ["byUid"] = uid,
                    ["result"] = ok ? "Served" : "Denied",
                    ["detail"] = ok ? "report update task marked done" : "report update task done refused: " + (dat.Columns.Contains("err") && dat.Rows.Count > 0 ? dat.Rows[0]["err"] : "no result")
                }.ToString());

            return ok ? Ok() : NotFound();
        }

        // Assignee-side sharing (sql/028): whoever was assigned a task shares it with colleagues in
        // their own company who hold the task's permission. The procs check the caller is the
        // task's assignee and the colleague is a current candidate. (The assigner shares from
        // CMS's Track Assigned Tasks.)
        [HttpGet("task/{taskId:int}/shares")]
        public IActionResult Shares(int taskId)
        {
            int uid = CurrentUID();
            if (uid == 0) return Unauthorized();

            var p = new JObject { ["taskId"] = taskId, ["side"] = "assignee" }.ToString();
            var shares = DB.GetDB("exec MBX_GetTaskShares @uid, @taskId, @side", uid, p);
            if (shares.Columns.Contains("err")) return NotFound();
            var candidates = DB.GetDB("exec MBX_GetTaskShareCandidates @uid, @taskId, @side", uid, p);
            if (candidates.Columns.Contains("err")) return NotFound();

            // Newtonsoft, not Ok(): this app's System.Text.Json writes every JValue as [] (no UIDs or names).
            return Content(JsonConvert.SerializeObject(new { shares, candidates }), "application/json");
        }

        [HttpPost("task/{taskId:int}/share")]
        public IActionResult Share(int taskId, [FromBody] ShareRequest req)
        {
            int uid = CurrentUID();
            if (uid == 0) return Unauthorized();
            string access = req?.Access ?? "";
            if (access != "manage" && access != "read" && access != "none") return BadRequest();

            // Already shared with this person? Only a NEW share sends the email (not an access change or removal).
            bool isNew = access != "none" && !AlreadyShared(uid, taskId, req.ShareUid);

            var dat = DB.GetDB("exec MBX_SetTaskShare @uid, @taskId, @shareUid, @access, @side", uid,
                new JObject { ["taskId"] = taskId, ["shareUid"] = req.ShareUid, ["access"] = access, ["side"] = "assignee" }.ToString());
            if (dat.Rows.Count == 0) return NotFound();
            if (dat.Columns.Contains("err")) return Ok(new { status = dat.Rows[0]["err"].ToString() });
            if (isNew) SendTaskSharedEmail(uid, taskId, req.ShareUid, access);
            return Ok(new { status = "ok" });
        }

        private static bool AlreadyShared(int uid, int taskId, int shareUid)
        {
            var cur = DB.GetDB("exec MBX_GetTaskShares @uid, @taskId, @side", uid,
                new JObject { ["taskId"] = taskId, ["side"] = "assignee" }.ToString());
            if (cur.Columns.Contains("err") || !cur.Columns.Contains("UID")) return false;
            foreach (System.Data.DataRow r in cur.Rows)
                if (Convert.ToInt32(r["UID"]) == shareUid) return true;
            return false;
        }

        // Secure email to the colleague a task was just shared with (John, 2026-12-01): link-only,
        // like the new-message notification. Best-effort: a failed email never fails the share.
        private static void SendTaskSharedEmail(int uid, int taskId, int shareUid, string access)
        {
            try
            {
                var dat = DB.GetDB(
                    "select mi.MessageID, su.Email, su.Active, me.Fname + ' ' + me.Lname as SharerName, c.Company as SharerCompany " +
                    "from MBX_Task t join MBX_MessageItem mi on mi.MessageItemID = t.MessageItemID " +
                    "join Users su on su.UID = @shareUid join Users me on me.UID = @uid " +
                    "left join Companies c on c.CID = dbo.mycid(me.UID) where t.TaskID = @taskId",
                    uid, new JObject { ["shareUid"] = shareUid, ["taskId"] = taskId }.ToString());
                if (dat.Rows.Count == 0 || dat.Columns.Contains("err")) return;
                var r = dat.Rows[0];
                string email = r["Email"]?.ToString();
                if (string.IsNullOrEmpty(email) || !Convert.ToBoolean(r["Active"])) return;
                Mail.SendTaskSharedNotification(email, shareUid, r["SharerName"]?.ToString(), r["SharerCompany"]?.ToString(),
                    access, Convert.ToInt32(r["MessageID"]));
            }
            catch { }
        }

        // Who else a task is shared with (sql/055), for the "Shared with you" banner: a colleague it
        // was shared with sees the list but can't change it. The proc checks the caller can see it.
        [HttpGet("task/{taskId:int}/shared-with")]
        public IActionResult SharedWith(int taskId)
        {
            int uid = CurrentUID();
            if (uid == 0) return Unauthorized();
            System.Data.DataTable dat;
            try { dat = DB.GetDB("exec MBX_GetTaskSharedWith @uid, @taskId", uid, new JObject { ["taskId"] = taskId }.ToString()); }
            catch { return NotFound(); }
            if (dat.Columns.Contains("err")) return NotFound();
            return Content(JsonConvert.SerializeObject(dat), "application/json");
        }
    }

    public class ShareRequest
    {
        public int ShareUid { get; set; }
        public string Access { get; set; }
    }
}

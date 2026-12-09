using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;

namespace CMSMailbox.Controllers
{
    [Route("inbox")]
    public class InboxController : MailboxControllerBase
    {
        // Folder is an allowlist, not passed through blindly — MBX_GetFolder also
        // returns nothing for anything it doesn't recognize, but there's no reason to
        // let an arbitrary string reach it.
        // account (sql/053): 0 = the session's own account, -1 = every linked company
        // account combined ("All companies"), or one linked account's UID. Each row says
        // which account it belongs to (AccountUID / AccountCompany) so the page can switch
        // to that account before opening it. In the combined view a message that reached
        // more than one of the person's accounts is listed once, under the session's own
        // account when it is one of them.
        [HttpGet("")]
        public IActionResult GetInbox([FromQuery] string folder = "inbox", [FromQuery] int account = 0)
        {
            int uid = CurrentUID();
            if (uid == 0) return Unauthorized();

            if (folder != "inbox" && folder != "archived" && folder != "sent") return BadRequest();

            // sql/054: All companies in one call (MBX_GetFolderAll). Until that proc exists the
            // call returns an "err" table and the per-account reads below are used instead.
            if (account == -1)
            {
                var one = DB.GetDB("exec MBX_GetFolderAll @uid, @root, @folder", uid,
                    new Newtonsoft.Json.Linq.JObject { ["root"] = RootUID(), ["folder"] = folder }.ToString());
                if (!one.Columns.Contains("err"))
                    return Ok(JsonConvert.SerializeObject(one));
            }

            var accounts = new System.Collections.Generic.List<int>();
            var companies = new System.Collections.Generic.Dictionary<int, string>();
            if (account == -1)
            {
                // Only the linked accounts that have any mail (received or sent), plus the
                // session's own — the same set the page shows as companies. A management user
                // can have hundreds of linked (toggle) accounts with none (John 2026-11-30:
                // 337 on QA), and reading each one's folder made the list take minutes.
                var la = DB.GetDB(
                    "select la.UID, la.Company from dbo.MBX_LinkedAccounts(@uid) la " +
                    "where la.UID = @cur " +
                    "or exists (select 1 from MBX_Recipient r where r.ToUID = la.UID) " +
                    "or exists (select 1 from MBX_Message m where m.FromUID = la.UID and m.IsDeleted = 0)",
                    RootUID(), new Newtonsoft.Json.Linq.JObject { ["cur"] = uid }.ToString());
                if (!la.Columns.Contains("err"))
                    foreach (System.Data.DataRow r in la.Rows)
                        if (int.TryParse(r["UID"]?.ToString(), out var u) && !accounts.Contains(u))
                        {
                            accounts.Add(u);
                            companies[u] = r["Company"]?.ToString() ?? "";
                        }
            }
            else
            {
                int one = ResolveAccount(account);
                if (one == 0) return StatusCode(403);
                accounts.Add(one);
                if (one != uid)
                {
                    var la = DB.GetDB("select UID, Company from dbo.MBX_LinkedAccounts(@uid)", RootUID());
                    if (!la.Columns.Contains("err"))
                        foreach (System.Data.DataRow r in la.Rows)
                            if (int.TryParse(r["UID"]?.ToString(), out var u)) companies[u] = r["Company"]?.ToString() ?? "";
                }
            }
            // The session's own account first, so its copy of a shared message wins.
            accounts.Remove(uid);
            if (account == -1 || account == 0 || account == uid) accounts.Insert(0, uid);

            // One MBX_GetFolder per account, a few at a time (each GetDB opens its own
            // connection); results are merged in account order so the de-dupe is stable.
            var results = new System.Data.DataTable[accounts.Count];
            string folderParams = new Newtonsoft.Json.Linq.JObject { ["folder"] = folder }.ToString();
            System.Threading.Tasks.Parallel.For(0, accounts.Count,
                new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 6 },
                i => { results[i] = DB.GetDB("exec MBX_GetFolder @uid, @folder", accounts[i], folderParams); });

            System.Data.DataTable all = null;
            var seen = new System.Collections.Generic.HashSet<string>();
            for (int i = 0; i < accounts.Count; i++)
            {
                int acct = accounts[i];
                var dat = results[i];
                if (dat == null || dat.Columns.Contains("err")) continue;
                if (!dat.Columns.Contains("AccountUID")) dat.Columns.Add("AccountUID", typeof(int));
                if (!dat.Columns.Contains("AccountCompany")) dat.Columns.Add("AccountCompany", typeof(string));
                if (all == null) all = dat.Clone();
                foreach (System.Data.DataRow r in dat.Rows)
                {
                    if (!seen.Add(r["MessageID"]?.ToString())) continue;
                    r["AccountUID"] = acct;
                    r["AccountCompany"] = companies.TryGetValue(acct, out var co) ? co : "";
                    all.ImportRow(r);
                }
            }
            if (all == null) all = new System.Data.DataTable();

            if (accounts.Count > 1 && all.Columns.Contains("DTCreated"))
            {
                var view = all.DefaultView;
                view.Sort = "DTCreated DESC";
                all = view.ToTable();
            }
            return Ok(JsonConvert.SerializeObject(all));
        }

        // Returns the message header + its item list (ItemType/ItemID/ItemLabel only —
        // no bytes here; bytes are only ever served by ItemController after a fresh
        // per-item access re-check). MBX_GetMessage itself gates on the caller
        // being a recipient OR the author of this message (author = the Sent folder).
        [HttpGet("{messageId:int}")]
        public IActionResult GetMessage(int messageId)
        {
            int uid = CurrentUID();
            if (uid == 0) return Unauthorized();

            var ds = DB.GetDBSet("exec MBX_GetMessage @uid, @messageId", uid, "{\"messageId\":" + messageId + "}");
            if (ds.Tables.Count == 0 || ds.Tables[0].Rows.Count == 0)
            {
                // Same table whether the message doesn't exist or this UID isn't a
                // recipient of it — never confirm which.
                return NotFound();
            }

            DB.GetDB("exec MBX_MarkRead @uid, @messageId", uid, "{\"messageId\":" + messageId + "}");

            return Ok(new
            {
                message = JsonConvert.SerializeObject(ds.Tables[0]),
                items = ds.Tables.Count > 1 ? JsonConvert.SerializeObject(ds.Tables[1]) : "[]"
            });
        }

        [HttpPost("{messageId:int}/archive")]
        // account (sql/053): the list's bulk Archive can act on rows from several of the
        // person's company accounts at once; each row's own account is passed and checked.
        public IActionResult SetArchived(int messageId, [FromBody] ArchiveRequest req, [FromQuery] int account = 0)
        {
            if (CurrentUID() == 0) return Unauthorized();
            int uid = ResolveAccount(account);
            if (uid == 0) return StatusCode(403);

            DB.GetDB("exec MBX_MarkArchived @uid, @messageId, @archived", uid,
                "{\"messageId\":" + messageId + ",\"archived\":" + (req.Archived ? 1 : 0) + "}");
            return Ok();
        }

        // Listing only — who this user is even allowed to reply to. This does NOT
        // itself authorize anything; MBX_SendReply independently re-derives the
        // allowed recipient set from the thread being replied to, so a forged/stale
        // client-side list can't be used to reach someone who isn't a real participant.
        [HttpGet("prior-senders")]
        public IActionResult GetPriorSenders()
        {
            int uid = CurrentUID();
            if (uid == 0) return Unauthorized();

            var dat = DB.GetDB("exec MBX_GetPriorSenders @uid", uid);
            return Ok(JsonConvert.SerializeObject(dat));
        }

        // CMSMailbox has no "new message" compose at all — every send here is a reply
        // within an existing thread. Recipients are always derived server-side from
        // the thread's own participants (see MBX_SendReply); there is no parameter for
        // an arbitrary recipient list, by design, since that's what makes "recipients
        // may only message prior senders" hold without a separate allowlist check.
        // Attaching a Form Application (or any item) from CMSMailbox is not supported
        // here either — composing/attaching only happens via CMSNEO's own share flow.
        [HttpPost("{messageId:int}/reply")]
        public IActionResult Reply(int messageId, [FromBody] ReplyRequest req)
        {
            int uid = CurrentUID();
            if (uid == 0) return Unauthorized();

            var dat = DB.GetDB("exec MBX_SendReply @uid, @replyToMessageId, @subject, @body", uid,
                new Newtonsoft.Json.Linq.JObject
                {
                    ["replyToMessageId"] = messageId,
                    ["subject"] = req.Subject ?? "",
                    ["body"] = req.Body ?? ""
                }.ToString());

            if (dat.Rows.Count == 0 || dat.Columns.Contains("err"))
            {
                // Same response whether the thread doesn't exist or uid isn't a
                // participant of it — MBX_SendReply's own guard returns no rows either way.
                return BadRequest();
            }

            // sql/029: email the reply's recipients (link only), as for a new message.
            // 2026-12-09: with the recipients whose email didn't go out, so the page can say so.
            var emailFailed = new System.Collections.Generic.List<ComposeController.EmailFailure>();
            if (int.TryParse(dat.Rows[0]["MessageID"]?.ToString(), out int newId))
                emailFailed = ComposeController.NotifyRecipients(uid, newId, req.EmailNote);

            return Ok(new { messageId = newId, emailFailed });
        }
    }

    public class ArchiveRequest
    {
        public bool Archived { get; set; }
    }

    public class ReplyRequest
    {
        public string Subject { get; set; }
        public string Body { get; set; }
        public string EmailNote { get; set; }
    }
}

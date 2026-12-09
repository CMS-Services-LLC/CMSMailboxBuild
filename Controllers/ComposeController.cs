using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CMSMailbox.Controllers
{
    // Phase 6 (sql/029): composing a new secure message in the mailbox, and file attachments on
    // messages and replies, separate from tasks.
    //
    // - A new message can go to anyone in the sender's CMS network (MBX_GetComposeRecipients);
    //   the recipient list is re-derived here on send, never taken from the page.
    // - Attachments are added by the message's own author right after sending (MBX_AddAttachment
    //   checks author + within the hour + at most 10). Size and type are checked here.
    // - Anyone who can read the message downloads them (MBX_CanReadMessage: author, recipient,
    //   or a colleague a task on it was shared with).
    // - New messages and replies email each recipient a link-only notification.
    public class ComposeController : MailboxControllerBase
    {
        public const long MaxAttachmentBytes = 25L * 1024 * 1024;
        public const int MaxAttachments = 10;

        // Allowed types, and the content type each is stored and served with. The browser's own
        // claim is ignored: a file served back with a type it chose (e.g. text/html) could run as
        // a page on this site.
        private static readonly Dictionary<string, string> AllowedTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".pdf"] = "application/pdf",
            [".doc"] = "application/msword",
            [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            [".xls"] = "application/vnd.ms-excel",
            [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            [".ppt"] = "application/vnd.ms-powerpoint",
            [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            [".png"] = "image/png",
            [".jpg"] = "image/jpeg",
            [".jpeg"] = "image/jpeg",
            [".gif"] = "image/gif",
            [".txt"] = "text/plain",
            [".csv"] = "text/csv",
            [".zip"] = "application/zip"
        };

        [HttpGet("inbox/compose-recipients")]
        public IActionResult ComposeRecipients()
        {
            int uid = CurrentUID();
            if (uid == 0) return Unauthorized();
            return Ok(JsonConvert.SerializeObject(DB.GetDB("exec MBX_GetComposeRecipients @uid", uid)));
        }

        [HttpPost("inbox/compose")]
        public IActionResult Compose([FromBody] ComposeRequest req)
        {
            int uid = CurrentUID();
            if (uid == 0) return Unauthorized();

            string subject = (req?.Subject ?? "").Trim();
            if (subject == "") return Ok(new { status = "subject_required" });
            if (subject.Length > 255) subject = subject.Substring(0, 255);
            var wanted = (req?.ToUIDs ?? new List<int>()).Distinct().ToList();
            if (wanted.Count == 0) return Ok(new { status = "recipients_required" });

            var allowed = new HashSet<int>(DB.GetDB("exec MBX_GetComposeRecipients @uid", uid).Rows
                .Cast<DataRow>().Select(r => Convert.ToInt32(r["UID"])));
            if (wanted.Any(w => !allowed.Contains(w))) return Ok(new { status = "recipient_not_allowed" });

            var msg = DB.GetDB("exec MBX_SendMessage @uid, @subject, @body", uid,
                new JObject { ["subject"] = subject, ["body"] = req.Body ?? "" }.ToString());
            if (msg.Rows.Count == 0 || msg.Columns.Contains("err")) return Ok(new { status = "error" });
            int messageId = (int)decimal.Parse(msg.Rows[0]["MessageID"].ToString());

            DB.GetDB("exec MBX_AddRecipients @messageId, @recipientUIDsCSV", uid,
                new JObject { ["messageId"] = messageId, ["recipientUIDsCSV"] = string.Join(",", wanted) }.ToString());

            var emailFailed = NotifyRecipients(uid, messageId, req.EmailNote);
            return Ok(new { status = "ok", messageId, emailFailed });
        }

        // sql/042: a direct recipient forwards a message to colleagues in their own company. The
        // proc checks the caller is a recipient and re-derives who they may forward to; it copies
        // the original's text and attachments into a new message (tasks and records stay behind).
        [HttpGet("inbox/{messageId:int}/forward-recipients")]
        public IActionResult ForwardRecipients(int messageId)
        {
            int uid = CurrentUID();
            if (uid == 0) return Unauthorized();
            return Ok(JsonConvert.SerializeObject(DB.GetDB("exec MBX_GetForwardRecipients @uid, @messageId", uid,
                new JObject { ["messageId"] = messageId }.ToString())));
        }

        [HttpPost("inbox/{messageId:int}/forward")]
        public IActionResult Forward(int messageId, [FromBody] ForwardRequest req)
        {
            int uid = CurrentUID();
            if (uid == 0) return Unauthorized();

            var wanted = (req?.ToUIDs ?? new List<int>()).Distinct().ToList();
            if (wanted.Count == 0) return Ok(new { status = "recipients_required" });

            // Positional binding (see DB.GetDB): send every parameter in proc order.
            var dat = DB.GetDB("exec MBX_ForwardMessage @uid, @messageId, @note, @recipientUIDsCSV", uid, new JObject
            {
                ["messageId"] = messageId,
                ["note"] = req.Note ?? "",
                ["recipientUIDsCSV"] = string.Join(",", wanted)
            }.ToString());
            if (dat.Rows.Count == 0) return Ok(new { status = "error" });
            if (dat.Columns.Contains("err")) return Ok(new { status = dat.Rows[0]["err"].ToString() });
            int newId = (int)decimal.Parse(dat.Rows[0]["MessageID"].ToString());

            var emailFailed = NotifyRecipients(uid, newId, req.EmailNote);
            return Ok(new { status = "ok", messageId = newId, emailFailed });
        }

        // Link-only email to each recipient of a message the caller just sent (new or reply).
        // A recipient who still has to set up (never signed in, or reset by User Admin > Reset >
        // Secure Email Setup) gets the activation email instead, as with CMS's Share/Assign.
        // A failed email never fails the send: the message is already in the recipient's mailbox.
        // emailNote (2026-12-01, John): the sender's optional message, shown in the email itself.
        // 2026-12-09 (John): returns the recipients whose email didn't go out (no address on file, address
        // refused, mail server down), each logged as 'NotifyEmailFailed', so the page can tell the sender.
        public static List<EmailFailure> NotifyRecipients(int uid, int messageId, string emailNote = "")
        {
            var failed = new List<EmailFailure>();
            SaveEmailNote(uid, messageId, emailNote);
            var dat = DB.GetDB("exec MBX_GetMessageRecipientEmails @uid, @messageId", uid,
                new JObject { ["messageId"] = messageId }.ToString());
            if (dat.Columns.Contains("err")) return failed;
            foreach (DataRow r in dat.Rows)
            {
                int toUid = Convert.ToInt32(r["UID"]);
                string email = r["Email"]?.ToString()?.Trim();
                string reason;
                try
                {
                    if (string.IsNullOrEmpty(email)) reason = "no_email";
                    else
                    {
                        if (SendActivationEmailIfNeeded(uid, toUid, messageId, email, r["SenderName"]?.ToString(), emailNote)) continue;
                        Mail.SendNewMessageNotification(email, toUid, r["SenderName"]?.ToString(), r["SenderCompany"]?.ToString(), messageId, emailNote);
                        continue;
                    }
                }
                catch (Exception ex)
                {
                    reason = Mail.FailureReason(ex);
                    LogEmailFailure(uid, messageId, toUid, ex.GetType().Name + ": " + ex.Message);
                }
                if (reason == "no_email") LogEmailFailure(uid, messageId, toUid, "no email address on file");
                failed.Add(EmailFailureFor(toUid, reason));
            }
            return failed;
        }

        public class EmailFailure
        {
            public string Name { get; set; }
            public string Company { get; set; }
            public string Reason { get; set; }   // no_email | rejected | mail_server (see Mail.FailureReason)
        }

        private static EmailFailure EmailFailureFor(int toUid, string reason)
        {
            var who = ("", "");
            try { who = Mail.Recipient(toUid); } catch { }
            return new EmailFailure { Name = who.Item1 == "" ? "A recipient" : who.Item1, Company = who.Item2, Reason = reason };
        }

        private static void LogEmailFailure(int uid, int messageId, int toUid, string detail)
        {
            try
            {
                DB.GetDB("exec insertAction @uid, @title, @sp, @params, @results", uid, new JObject
                {
                    ["title"] = "NotifyEmailFailed",
                    ["sp"] = "Mail.SendNewMessageNotification",
                    ["params"] = "xuid=" + toUid + ",messageId=" + messageId,
                    ["results"] = detail.Length > 4000 ? detail.Substring(0, 4000) : detail
                }.ToString());
            }
            catch { }
        }

        // sql/056 (John, 2026-12-01): keep the email's message with the message, so the mailbox
        // shows it too. Only the sender, once; skipped quietly when 056 isn't on the database.
        public static void SaveEmailNote(int uid, int messageId, string emailNote)
        {
            string n = (emailNote ?? "").Trim();
            if (n == "") return;
            if (n.Length > Mail.EmailNoteMax) n = n.Substring(0, Mail.EmailNoteMax);
            DB.GetDB("exec MBX_SetMessageEmailNote @uid, @messageId, @note", uid,
                new JObject { ["messageId"] = messageId, ["note"] = n }.ToString());
        }

        // Port of CMS MailboxShareController.SendActivationEmailIfNeeded (sql/016, 017). A random 256-bit
        // token goes only into the email; the database keeps its SHA-256. MBX_CreateActivation decides
        // whether this recipient still needs to set up and stores the link only then.
        // Returns true when the activation email was sent.
        private static bool SendActivationEmailIfNeeded(int fromUid, int toUid, int messageId, string email, string senderName = "", string note = "")
        {
            byte[] raw = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            string token = Convert.ToHexString(raw).ToLowerInvariant();
            string tokenHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(token)));

            var dat = DB.GetDB("exec MBX_CreateActivation @uid, @xuid, @messageId, @tokenHash", fromUid,
                new JObject { ["xuid"] = toUid, ["messageId"] = messageId, ["tokenHash"] = tokenHash }.ToString());
            // A skip is logged by the proc itself (a_Suite_Actions 'ActivationSkipped'); a failed call is logged here.
            if (dat.Rows.Count == 0 || dat.Columns.Contains("err"))
            {
                string err = dat.Columns.Contains("err") ? dat.Rows[0]["err"].ToString() : "no rows";
                DB.GetDB("exec insertAction @uid, @title, @sp, @params, @results", fromUid, new JObject
                {
                    ["title"] = "ActivationError",
                    ["sp"] = "MBX_CreateActivation",
                    ["params"] = "xuid=" + toUid + ",messageId=" + messageId,
                    ["results"] = err.Length > 4000 ? err.Substring(0, 4000) : err
                }.ToString());
                return false;
            }
            if (dat.Rows[0]["NeedsActivation"]?.ToString() != "True") return false;

            string firstName = dat.Rows[0]["FirstName"]?.ToString();
            if (string.IsNullOrWhiteSpace(firstName)) firstName = "there";

            // The token rides in the fragment (#), which browsers never send to a server or in a Referer.
            string link = DB.Url.TrimEnd('/') + "/activate.html#t=" + token;
            // The recipient's CMS username, shown in the email (2026-11-06). Read-only lookup of the one recipient.
            var un = DB.GetDB("select UserName from Users where UID = @xuid", fromUid, new JObject { ["xuid"] = toUid }.ToString());
            string username = (un.Rows.Count > 0 && un.Columns.Contains("UserName")) ? un.Rows[0]["UserName"]?.ToString() : null;
            if (Mail.SendActivation(email, toUid, firstName, link, username, senderName, note)) return true;

            // Send failed: retire the unsent link (logged as 'ActivationEmailFailed'); the caller sends the plain notification.
            DB.GetDB("exec MBX_ActivationEmailFailed @uid, @tokenHash", fromUid, new JObject { ["tokenHash"] = tokenHash }.ToString());
            return false;
        }

        [HttpPost("inbox/{messageId:int}/attachments")]
        [RequestSizeLimit(MaxAttachmentBytes + 1024 * 1024)]
        [RequestFormLimits(MultipartBodyLengthLimit = MaxAttachmentBytes + 1024 * 1024)]
        public IActionResult AddAttachment(int messageId)
        {
            int uid = CurrentUID();
            if (uid == 0) return Unauthorized();
            if (Request.Form.Files.Count != 1) return Ok(new { status = "one_file_per_request" });

            var file = Request.Form.Files[0];
            string name = Path.GetFileName(file.FileName ?? "");
            if (name == "") return Ok(new { status = "bad_file" });
            if (!AllowedTypes.TryGetValue(Path.GetExtension(name), out string contentType)) return Ok(new { status = "type_not_allowed" });
            if (file.Length == 0) return Ok(new { status = "empty_file" });
            if (file.Length > MaxAttachmentBytes) return Ok(new { status = "too_large" });
            if (name.Length > 255) name = name.Substring(name.Length - 255);

            byte[] bytes;
            using (var ms = new MemoryStream()) { file.CopyTo(ms); bytes = ms.ToArray(); }

            // Binary parameter: DB.GetDB can't pass bytes (same as DRViewController.AddDoc).
            var dat = new DataTable();
            using (var da = new SqlDataAdapter("exec MBX_AddAttachment @uid, @messageId, @fileName, @contentType, @bytes", DB.ConnectionString))
            {
                da.SelectCommand.CommandTimeout = 180;
                da.SelectCommand.Parameters.AddWithValue("@uid", uid);
                da.SelectCommand.Parameters.AddWithValue("@messageId", messageId);
                da.SelectCommand.Parameters.AddWithValue("@fileName", name);
                da.SelectCommand.Parameters.AddWithValue("@contentType", contentType);
                da.SelectCommand.Parameters.Add("@bytes", SqlDbType.VarBinary, -1).Value = bytes;
                try { da.Fill(dat); } catch { return Ok(new { status = "error" }); }
            }
            if (dat.Rows.Count == 0) return Ok(new { status = "error" });
            if (dat.Columns.Contains("err")) return Ok(new { status = dat.Rows[0]["err"].ToString() });
            return Ok(new { status = "ok", attachmentId = dat.Rows[0]["AttachmentID"] });
        }

        [HttpGet("inbox/{messageId:int}/attachments")]
        public IActionResult ListAttachments(int messageId)
        {
            int uid = CurrentUID();
            if (uid == 0) return Unauthorized();
            return Ok(JsonConvert.SerializeObject(DB.GetDB("exec MBX_GetAttachments @uid, @messageId", uid,
                new JObject { ["messageId"] = messageId }.ToString())));
        }

        // The whole conversation this message is part of (sql/030): every message in the thread
        // the caller can read, oldest first, each with its attachments.
        [HttpGet("inbox/{messageId:int}/thread")]
        public IActionResult Thread(int messageId)
        {
            int uid = CurrentUID();
            if (uid == 0) return Unauthorized();

            var ds = DB.GetDBSet("exec MBX_GetThread @uid, @messageId", uid,
                new JObject { ["messageId"] = messageId }.ToString());
            if (ds.Tables.Count == 0 || ds.Tables[0].Rows.Count == 0) return NotFound();

            // sql/056: the message each one carried in its notification email ("EmailNote"), for
            // the messages MBX_GetThread just returned (it did the access check).
            var msgs = ds.Tables[0];
            if (msgs.Columns.Contains("MessageID") && !msgs.Columns.Contains("EmailNote"))
            {
                var ids = string.Join(",", msgs.Rows.Cast<DataRow>().Select(r => r["MessageID"].ToString()));
                var notes = DB.GetDB("exec MBX_GetMessageEmailNotes @uid, @messageIDsCSV", uid,
                    new JObject { ["messageIDsCSV"] = ids }.ToString());
                if (!notes.Columns.Contains("err") && notes.Columns.Contains("Note"))
                {
                    var byId = notes.Rows.Cast<DataRow>().ToDictionary(r => r["MessageID"].ToString(), r => r["Note"]?.ToString());
                    msgs.Columns.Add("EmailNote", typeof(string));
                    foreach (DataRow r in msgs.Rows)
                        if (byId.TryGetValue(r["MessageID"].ToString(), out var n)) r["EmailNote"] = n;
                }
            }

            return Ok(new
            {
                messages = JsonConvert.SerializeObject(ds.Tables[0]),
                attachments = ds.Tables.Count > 1 ? JsonConvert.SerializeObject(ds.Tables[1]) : "[]",
                // sql/035: the tasks on the thread's messages (absent before 035 is run).
                tasks = ds.Tables.Count > 2 ? JsonConvert.SerializeObject(ds.Tables[2]) : "[]"
            });
        }

        [HttpGet("attachment/{attachmentId:int}")]
        public IActionResult Download(int attachmentId)
        {
            int uid = CurrentUID();
            if (uid == 0) return Unauthorized();
            var dat = DB.GetDB("exec MBX_GetAttachment @uid, @attachmentId", uid,
                new JObject { ["attachmentId"] = attachmentId }.ToString());
            if (dat.Rows.Count == 0 || dat.Columns.Contains("err") || dat.Rows[0]["Bytes"] == DBNull.Value) return NotFound();

            // Always a download (Content-Disposition: attachment), typed from the extension.
            string fileName = dat.Rows[0]["FileName"]?.ToString() ?? "attachment";
            string type = AllowedTypes.TryGetValue(Path.GetExtension(fileName), out string t) ? t : "application/octet-stream";
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            return File((byte[])dat.Rows[0]["Bytes"], type, fileName);
        }
    }

    public class ForwardRequest
    {
        public List<int> ToUIDs { get; set; }
        public string Note { get; set; }
        public string EmailNote { get; set; }
    }

    public class ComposeRequest
    {
        public List<int> ToUIDs { get; set; }
        public string Subject { get; set; }
        public string Body { get; set; }
        public string EmailNote { get; set; }
    }
}

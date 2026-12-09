using System.Collections.Generic;
using System.Data;
using MailKit.Net.Smtp;
using MimeKit;

namespace CMSMailbox
{
    // Minimal port of CMS\sendMail.cs's csMail — only the new-IP verification email,
    // since that's the one piece of CMS's login flow this app's own login needs to
    // replicate. Reads the same NEO_NoReplyEmailCreds table CMS uses.
    public static class Mail
    {
        private static List<string> Creds()
        {
            List<string> creds = new List<string>();
            DataTable d = DB.GetDB("select * from NEO_NoReplyEmailCreds where active=1", 0, "{}");
            creds.Add(d.Rows[0]["MsgFromName"].ToString());
            creds.Add(d.Rows[0]["MsgFromAddr"].ToString());
            creds.Add(d.Rows[0]["MsgFromUser"].ToString());
            creds.Add(d.Rows[0]["MsgFromPwd"].ToString());
            return creds;
        }

        // Thin branded footer appended to every email this app sends.
        private const string Footer =
            "<table role=\"presentation\" cellspacing=\"0\" cellpadding=\"0\" border=\"0\" width=\"100%\" style=\"margin:20px 0 0; background-color:#ffffff; border-top:3px solid #015390;\">" +
              "<tr><td style=\"padding:10px 16px; text-align:center; background-color:#f8fafc;\">" +
                "<table role=\"presentation\" cellspacing=\"0\" cellpadding=\"0\" border=\"0\" width=\"100%\"><tr>" +
                  "<td style=\"text-align:center; padding-bottom:6px;\">" +
                    "<span style=\"font-size:13px; color:#333333; font-weight:600;\">Access full CMS operations &rarr; </span>" +
                    "<a href=\"https://portal.cms-services.net\" target=\"_blank\" style=\"display:inline-block; background-color:#015390; color:#ffffff; padding:6px 16px; font-size:13px; font-weight:bold; text-decoration:none; border-radius:4px;\">Log In to Portal</a>" +
                  "</td>" +
                "</tr></table>" +
              "</td></tr>" +
              "<tr><td style=\"padding:6px 16px; background-color:#015390; color:#ffffff; font-size:10px; line-height:1.4; text-align:center;\">" +
                "CMS Secure Email &nbsp;&middot;&nbsp; Confidential &ndash; intended only for the named recipient(s)." +
              "</td></tr>" +
            "</table>";

        // Name and company of the user an email goes to, by UID, or by email when only that is known
        // (the IP validation email). Empty strings when not found.
        internal static (string Name, string Company) Recipient(int uid, string email = "")
        {
            const string sql = "select top 1 u.Fname + ' ' + u.Lname as Name, c.Company " +
                "from Users u left join Companies c on c.CID = dbo.mycid(u.UID) ";
            var d = uid > 0
                ? DB.GetDB(sql + "where u.UID = @uid", uid)
                : DB.GetDB(sql + "where u.Email = @email and u.Active = 1 order by u.UID", 0,
                    new Newtonsoft.Json.Linq.JObject { ["email"] = email ?? "" }.ToString());
            if (d.Rows.Count == 0 || !d.Columns.Contains("Name")) return ("", "");
            return (d.Rows[0]["Name"]?.ToString() ?? "", d.Rows[0]["Company"]?.ToString() ?? "");
        }

        // The small grey automated-notification note on the new-message email.
        private const string NotificationDisclaimer =
            "This is an automated notification from CMS Secure Mailbox. " +
            "It does not contain any confidential information — sign in to CMS Secure Mailbox with your own " +
            "credentials to view the message. If you were not expecting this message, please " +
            "contact your system administrator.";

        // Every secure email, top to bottom (John, 2026-10-29): the message itself, "Do not reply to
        // this email.", "To: Name (Company)", the CMS logo (embedded as cid:cmslogo, so it shows without
        // "download pictures"), the small disclaimer (if any), then Footer.
        // Keep in step with CMS's csMail.SecureBody.
        private static MimeEntity SecureBody(string html, (string Name, string Company) to, string disclaimer = "")
        {
            var builder = new BodyBuilder();
            string logo = "";
            using (var s = typeof(Mail).Assembly.GetManifestResourceStream("EmailLogo.png"))
            {
                if (s != null)
                {
                    builder.LinkedResources.Add("cms_logo.png", s).ContentId = "cmslogo";
                    logo = "<p style=\"margin:16px 0;\"><img src=\"cid:cmslogo\" alt=\"CMS\" width=\"300\" height=\"59\" style=\"display:block; border:0;\"></p>";
                }
            }
            string name = System.Net.WebUtility.HtmlEncode((to.Name ?? "").Trim());
            string company = System.Net.WebUtility.HtmlEncode((to.Company ?? "").Trim());
            string toLine = name == "" && company == "" ? "" :
                "<p style=\"font-size:14px; color:#333333;\">To: <b>" + name + "</b>" +
                (company == "" ? "" : (name == "" ? "" : " ") + "(" + company + ")") + "</p>";

            builder.HtmlBody =
                html +
                "<p style=\"font-size:13px; color:#cc0000; font-weight:bold;\">Do not reply to this email.</p>" +
                toLine +
                logo +
                (disclaimer == "" ? "" : "<p style=\"font-size:11px; color:#777777;\">" + disclaimer + "</p>") +
                Footer;
            return builder.ToMessageBody();
        }

        public static void SendIPAuth(string email, string auth)
        {
            var creds = Creds();

            var message = new MimeMessage();
            message.From.Add(new MailboxAddress(creds[0], creds[1]));
            message.To.Add(new MailboxAddress("", email));
            message.Subject = "CMS Secure Mailbox IP Validation";
            message.Body = SecureBody(
                "<p>You have attempted to log in to the CMS Secure Mailbox from an unknown location.</p>" +
                "<p>Please click the link below to validate this location and enter the site.</p>" +
                @"<p><a href=""" + DB.Url + @"/Validate?auth=" + auth + @""">Validate my IP Address</a></p>" +
                "<p style=\"color:red\">*** If you believe a login was attempted by someone other than yourself, please click the link below.</p>" +
                @"<p><a href=""" + DB.Url + @"/Validate?deny=" + auth + @""">Deny Validation from this IP Address</a></p>",
                Recipient(0, email));

            using (var client = new SmtpClient())
            {
                client.Connect("smtp.office365.com", 587);
                client.Authenticate(creds[2], creds[3]);
                client.Send(message);
                client.Disconnect(true);
            }
        }

        private const int ActivationHours = 48;   // must match MBX_CreateActivation's dateadd(hour, 48, ...)
        private const string SupportEmailAddr = "info@cms-services.net";
        private const string SupportUrl = "https://www.cms-services.net";
        private const string CompanyName = "CMS Services";

        // The first-time setup email for a message sent from the mailbox itself. Same wording as CMS's
        // (MailboxShareController.SendActivationEmailIfNeeded); keep the two in step. False if it didn't send.
        // 2026-12-01 (John): the sender's optional message, shown in the email itself (empty when none).
        // Keep in step with CMS's MailboxShareController.EmailNoteHtml.
        public const int EmailNoteMax = 1000;
        public static string EmailNoteHtml(string senderName, string senderCompany, string note)
        {
            if (string.IsNullOrWhiteSpace(note)) return "";
            note = note.Trim();
            if (note.Length > EmailNoteMax) note = note.Substring(0, EmailNoteMax);
            string from = string.IsNullOrEmpty(senderName) ? "the sender" :
                System.Net.WebUtility.HtmlEncode(senderName) + (string.IsNullOrEmpty(senderCompany) ? "" : " (" + System.Net.WebUtility.HtmlEncode(senderCompany) + ")");
            return "<div style=\"border-left:3px solid #3d719c;background:#f5f8fb;padding:8px 12px;margin:12px 0;\">" +
                "<div style=\"font-size:12px;color:#555555;margin-bottom:4px;\">Message from " + from + ":</div>" +
                "<div style=\"font-size:14px;color:#222222;\">" + System.Net.WebUtility.HtmlEncode(note).Replace("\r\n", "\n").Replace("\n", "<br>") + "</div></div>";
        }

        // 2026-12-01 (John): the new layout (WelcomeBody, EmailTemplates\Welcome.html), same as CMS's.
        // senderName/note: the sender's optional message, when this email replaces the notification.
        public static bool SendActivation(string email, int toUid, string firstName, string link, string username = null,
            string senderName = "", string note = "")
        {
            try
            {
                var creds = Creds();
                var message = new MimeMessage();
                message.From.Add(new MailboxAddress(creds[0], creds[1]));
                message.To.Add(new MailboxAddress("", email));
                message.Subject = "Welcome to CMS Secure Email – Activate Your Account";
                message.Body = WelcomeBody(firstName, Recipient(toUid), username, link, ActivationHours,
                    SupportEmailAddr, SupportUrl, senderName, note);

                using (var client = new SmtpClient())
                {
                    client.Connect("smtp.office365.com", 587);
                    client.Authenticate(creds[2], creds[3]);
                    client.Send(message);
                    client.Disconnect(true);
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        // A new secure message (or reply) sent from the mailbox itself (sql/029). Same wording as
        // CMS's notification (MailboxShareController.SendShareNotificationEmails): no content, only
        // a link, and the sender's name and company in the subject.
        // The secure-email layout family (John, 2026-12-01): EmailTemplates\*.html, embedded as Email<Name>.html
        // (SecureMessage, Welcome, and in CMS TaskReminder). The same helpers live in the other app
        // (CMS csMail / CMSMailbox Mail); keep the two in step and the shared templates identical.
        // values: placeholder -> already HTML-encoded text; dropBlocks: <!--X-->...<!--/X--> sections to remove.
        private static string LayoutHtml(string resource, IDictionary<string, string> values, params string[] dropBlocks)
        {
            string html;
            using (var s = typeof(Mail).Assembly.GetManifestResourceStream(resource))
            using (var r = new System.IO.StreamReader(s))
                html = r.ReadToEnd();
            int start = html.IndexOf("<table", System.StringComparison.Ordinal);   // drop the template's header comment
            if (start > 0) html = html.Substring(start);
            foreach (var b in dropBlocks)
                html = System.Text.RegularExpressions.Regex.Replace(html, "<!--" + b + "-->.*?<!--/" + b + "-->", "",
                    System.Text.RegularExpressions.RegexOptions.Singleline);
            foreach (var kv in values)
                html = html.Replace("{{" + kv.Key + "}}", kv.Value);
            return html;
        }

        // 2026-12-01 (John): clicked buttons turned purple. Outlook (desktop) wraps a visited link in
        // span.MsoHyperlinkFollowed with its own colour, which beats inline styles; this resets it, and pins
        // the button (a.cmsbtn) and blue links (a.cmslink) to their colours in every link state.
        private const string LayoutStyle = "<style type=\"text/css\">" +
            "span.MsoHyperlink, span.MsoHyperlinkFollowed { color: inherit !important; mso-style-priority: 99 !important; } " +
            "a.cmsbtn, a.cmsbtn:link, a.cmsbtn:visited, a.cmsbtn:hover, a.cmsbtn:active, a.cmsbtn span, a.cmsbtn font " +
            "{ color: #ffffff !important; text-decoration: none !important; } " +
            "a.cmsbtn, a.cmsbtn:link, a.cmsbtn:visited, a.cmsbtn:hover, a.cmsbtn:active { background-color: #0b5394 !important; } " +
            "a.cmslink, a.cmslink:link, a.cmslink:visited, a.cmslink:hover, a.cmslink:active, a.cmslink span, a.cmslink font " +
            "{ color: #0b5394 !important; } " +
            "</style>";

        // The logo and whichever icons the html uses go in as embedded images (cid:), so they show
        // without "download pictures".
        private static MimeEntity LayoutBody(string html)
        {
            var builder = new BodyBuilder();
            foreach (var (res, cid) in new[] { ("EmailLogo.png", "cmslogo"), ("EmailIconLock.png", "icon_lock"),
                ("EmailIconPerson.png", "icon_person"), ("EmailIconLaptop.png", "icon_laptop"), ("EmailIconShield.png", "icon_shield"),
                ("EmailIconKey.png", "icon_key"), ("EmailIconClock.png", "icon_clock") })
            {
                if (!html.Contains("cid:" + cid + "\"")) continue;
                var st = typeof(Mail).Assembly.GetManifestResourceStream(res);
                if (st == null) continue;
                var ms = new System.IO.MemoryStream();
                st.CopyTo(ms);
                st.Dispose();
                builder.LinkedResources.Add(cid + ".png", ms.ToArray()).ContentId = cid;
            }
            builder.HtmlBody = "<!DOCTYPE html><html><head><meta charset=\"utf-8\">" + LayoutStyle + "</head><body style=\"margin:0; padding:0; background-color:#ffffff;\">" +
                html + "</body></html>";
            return builder.ToMessageBody();
        }

        private static string LayoutEncode(string v) => System.Net.WebUtility.HtmlEncode((v ?? "").Trim());
        private static string LayoutNoteText(string note)
        {
            note = (note ?? "").Trim();
            if (note.Length > 1000) note = note.Substring(0, 1000);
            return LayoutEncode(note).Replace("\r\n", "\n").Replace("\n", "<br>");
        }
        private static string LayoutNoteHead(string senderName) =>
            LayoutEncode(("Message from " + (string.IsNullOrWhiteSpace(senderName) ? "the sender" : senderName.Trim())).ToUpperInvariant());

        // "New Secure Message" email (EmailTemplates\SecureMessage.html).
        public static MimeEntity SecureMessageBody(string fromName, string fromCompany, (string Name, string Company) to,
            string note, string link, string portalUrl)
        {
            var E = (System.Func<string, string>)LayoutEncode;
            return LayoutBody(LayoutHtml("EmailSecureMessage.html", new Dictionary<string, string>
            {
                ["FROM_NAME"] = E(fromName),
                ["FROM_COMPANY"] = E(fromCompany),
                ["TO_NAME"] = E(to.Name),
                ["TO_COMPANY"] = E(to.Company),
                ["NOTE_HEAD"] = LayoutNoteHead(fromName),
                ["NOTE_TEXT"] = LayoutNoteText(note),
                ["LINK"] = E(link),
                ["PORTAL_URL"] = E(string.IsNullOrEmpty(portalUrl) ? "https://portal.cms-services.net" : portalUrl)
            }, string.IsNullOrWhiteSpace(note) ? new[] { "NOTE" } : new string[0]));
        }

        // "Welcome to CMS Secure Email - Activate Your Account" (EmailTemplates\Welcome.html; John 2026-12-01).
        // note: the sender's optional "Include a message in the email" text (raw), shown when this
        // activation email takes the place of the new-message notification.
        public static MimeEntity WelcomeBody(string firstName, (string Name, string Company) to, string username, string link,
            int hours, string supportEmail, string supportUrl, string senderName = "", string note = "")
        {
            var E = (System.Func<string, string>)LayoutEncode;
            var drop = new List<string>();
            if (string.IsNullOrWhiteSpace(note)) drop.Add("NOTE");
            if (string.IsNullOrWhiteSpace(username)) drop.Add("USERNAME");
            string toLine = E(to.Name) + (string.IsNullOrWhiteSpace(to.Company) ? "" :
                (string.IsNullOrWhiteSpace(to.Name) ? "" : " ") + "(" + E(to.Company) + ")");
            return LayoutBody(LayoutHtml("EmailWelcome.html", new Dictionary<string, string>
            {
                ["FIRST_NAME"] = E(string.IsNullOrWhiteSpace(firstName) ? "there" : firstName),
                ["TO_LINE"] = toLine == "" ? "you" : toLine,
                ["NOTE_HEAD"] = LayoutNoteHead(senderName),
                ["NOTE_TEXT"] = LayoutNoteText(note),
                ["USERNAME"] = E(username),
                ["LINK"] = E(link),
                ["HOURS"] = hours.ToString(),
                ["SUPPORT_EMAIL"] = E(supportEmail),
                ["SUPPORT_URL"] = E(supportUrl)
            }, drop.ToArray()));
        }

        // note: the sender's optional "Include a message in the email" text (raw; the layout encodes it).
        public static void SendNewMessageNotification(string email, int toUid, string senderName, string senderCompany, int messageId, string note = "")
        {
            var creds = Creds();
            string from = string.IsNullOrEmpty(senderName) ? "" :
                " from " + senderName + (string.IsNullOrEmpty(senderCompany) ? "" : " (" + senderCompany + ")");
            string link = DB.Url.TrimEnd('/') + "/?message=" + messageId;

            var message = new MimeMessage();
            message.From.Add(new MailboxAddress(creds[0], creds[1]));
            message.To.Add(new MailboxAddress("", email));
            message.Subject = "You have a new secure message" + from;
            message.Body = SecureMessageBody(senderName, senderCompany, Recipient(toUid), note, link, DB.CmsUrl);

            Send(creds, message);
        }

        // A colleague shared a task with this person (sql/026, 028; John 2026-12-01). Like the
        // new-message email: no task content, only who shared it, the access and a link.
        // Keep in step with CMS's MailboxShareController.SendTaskSharedEmail.
        public static void SendTaskSharedNotification(string email, int toUid, string sharerName, string sharerCompany, string access, int messageId)
        {
            var creds = Creds();
            string from = string.IsNullOrEmpty(sharerName) ? "" :
                " by " + sharerName + (string.IsNullOrEmpty(sharerCompany) ? "" : " (" + sharerCompany + ")");
            string link = DB.Url.TrimEnd('/') + "/?message=" + messageId;
            string what = access == "manage" ? "<b>Manage</b> (you can work on it)" : "<b>Read only</b> (you can open it and follow its status)";

            var message = new MimeMessage();
            message.From.Add(new MailboxAddress(creds[0], creds[1]));
            message.To.Add(new MailboxAddress("", email));
            message.Subject = "A task was shared with you" + from;
            message.Body = SecureBody(
                    "<p>A task in the CMS Secure Mailbox was shared with you" +
                    (string.IsNullOrEmpty(sharerName) ? "" : " by <b>" + System.Net.WebUtility.HtmlEncode(sharerName) +
                        (string.IsNullOrEmpty(sharerCompany) ? "" : " (" + System.Net.WebUtility.HtmlEncode(sharerCompany) + ")") + "</b>") +
                    ".</p>" +
                    "<p>Your access: " + what + ".</p>" +
                    "<p><a href=\"" + link + "\">Open it in the CMS Secure Mailbox</a></p>",
                Recipient(toUid), NotificationDisclaimer);

            Send(creds, message);
        }

        // 2026-12-09 (John): why a notification email didn't go out, as a short code the page turns into
        // plain words. "rejected": the mail server refused this address (mistyped or closed mailbox);
        // "mail_server": the mail server couldn't be reached or refused our sign-in (every recipient fails).
        public static string FailureReason(System.Exception ex)
        {
            if (ex is SmtpCommandException sc &&
                (sc.ErrorCode == SmtpErrorCode.RecipientNotAccepted || sc.ErrorCode == SmtpErrorCode.MessageNotAccepted))
                return "rejected";
            if (ex is MimeKit.ParseException || ex is System.FormatException) return "rejected";
            return "mail_server";
        }

        private static void Send(List<string> creds, MimeMessage message)
        {
            using (var client = new SmtpClient())
            {
                client.Connect("smtp.office365.com", 587);
                client.Authenticate(creds[2], creds[3]);
                client.Send(message);
                client.Disconnect(true);
            }
        }
    }
}

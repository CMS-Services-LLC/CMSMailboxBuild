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
        private static (string Name, string Company) Recipient(int uid, string email = "")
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

        public static bool SendActivation(string email, int toUid, string firstName, string link, string username = null, string noteHtml = "")
        {
            string body =
                "<p>Hello " + System.Net.WebUtility.HtmlEncode(firstName) + ",</p>" +
                "<p>Welcome to CMS Secure Email.</p>" + (noteHtml ?? "") +
                "<p>An account has been created for you. To get started, you must set your password and enable two-factor authentication (2FA). This only takes a couple of minutes.</p>" +
                // 2026-11-06 (John): the username too; setup signs straight in, so people didn't know it afterwards.
                (string.IsNullOrWhiteSpace(username) ? "" :
                    "<p><b>Your username:</b> " + System.Net.WebUtility.HtmlEncode(username) +
                    "<br>You'll sign in to CMS and CMS Secure Email with this username and the password you create.</p>") +
                "<p><b>Activate your account:</b><br><a href=\"" + link + "\">" + link + "</a></p>" +
                "<p>This link is unique to you and will expire in " + ActivationHours + " hours. It can only be used once.</p>" +
                "<p><b>What to expect:</b></p>" +
                "<ol>" +
                "<li>Click the link above.</li>" +
                "<li>Create a strong password.</li>" +
                "<li>Scan the QR code with an authenticator app (such as Google Authenticator, Microsoft Authenticator, Authy, or 1Password) and enter the 6-digit code to confirm.</li>" +
                "<li>Save your backup codes in a safe place (you will see them after setup).</li>" +
                "</ol>" +
                "<p><b>Important security notes:</b></p>" +
                "<ul>" +
                "<li>Never share your password or authenticator codes.</li>" +
                "<li>The activation link is only valid for a limited time.</li>" +
                "<li>If you did not expect this email, you can safely ignore it or contact support.</li>" +
                "</ul>" +
                "<p>If the link has expired or you need help, please contact <a href=\"mailto:" + SupportEmailAddr + "\">" + SupportEmailAddr + "</a> or visit <a href=\"" + SupportUrl + "\">" + SupportUrl + "</a>.</p>" +
                "<p>Thank you,<br>The CMS Secure Email Team<br>" + CompanyName + "<br>" + SupportEmailAddr + "</p>";

            try
            {
                var creds = Creds();
                var message = new MimeMessage();
                message.From.Add(new MailboxAddress(creds[0], creds[1]));
                message.To.Add(new MailboxAddress("", email));
                message.Subject = "Welcome to CMS Secure Email – Activate Your Account";
                message.Body = SecureBody(body, Recipient(toUid));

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
        // "New Secure Message" email (John, 2026-12-01; EmailTemplates\\SecureMessage.html, embedded).
        // Logo + icons go in as embedded images (cid:) so they show without "download pictures".
        // Keep in step with the other app's copy (CMS csMail / CMSMailbox Mail).
        public static MimeEntity SecureMessageBody(string fromName, string fromCompany, (string Name, string Company) to,
            string note, string link, string portalUrl)
        {
            string E(string v) => System.Net.WebUtility.HtmlEncode((v ?? "").Trim());
            string html;
            using (var s = typeof(Mail).Assembly.GetManifestResourceStream("EmailSecureMessage.html"))
            using (var r = new System.IO.StreamReader(s))
                html = r.ReadToEnd();

            note = (note ?? "").Trim();
            if (note == "")
                html = System.Text.RegularExpressions.Regex.Replace(html, "<!--NOTE-->.*?<!--/NOTE-->", "",
                    System.Text.RegularExpressions.RegexOptions.Singleline);
            if (note.Length > 1000) note = note.Substring(0, 1000);

            html = html
                .Replace("{{FROM_NAME}}", E(fromName))
                .Replace("{{FROM_COMPANY}}", E(fromCompany))
                .Replace("{{TO_NAME}}", E(to.Name))
                .Replace("{{TO_COMPANY}}", E(to.Company))
                .Replace("{{NOTE_HEAD}}", E("Message from " + (string.IsNullOrWhiteSpace(fromName) ? "the sender" : fromName.Trim())).ToUpperInvariant())
                .Replace("{{NOTE_TEXT}}", E(note).Replace("\r\n", "\n").Replace("\n", "<br>"))
                .Replace("{{LINK}}", E(link))
                .Replace("{{PORTAL_URL}}", E(string.IsNullOrEmpty(portalUrl) ? "https://portal.cms-services.net" : portalUrl));

            var builder = new BodyBuilder();
            foreach (var (res, cid) in new[] { ("EmailLogo.png", "cmslogo"), ("EmailIconLock.png", "icon_lock"),
                ("EmailIconPerson.png", "icon_person"), ("EmailIconLaptop.png", "icon_laptop"), ("EmailIconShield.png", "icon_shield") })
            {
                var st = typeof(Mail).Assembly.GetManifestResourceStream(res);
                if (st == null) continue;
                var ms = new System.IO.MemoryStream();
                st.CopyTo(ms);
                st.Dispose();
                builder.LinkedResources.Add(cid + ".png", ms.ToArray()).ContentId = cid;
            }
            builder.HtmlBody = "<!DOCTYPE html><html><head><meta charset=\"utf-8\"></head><body style=\"margin:0; padding:0; background-color:#ffffff;\">" +
                html + "</body></html>";
            return builder.ToMessageBody();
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

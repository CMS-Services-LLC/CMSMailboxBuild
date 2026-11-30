using System.Linq;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace CMSMailbox.Controllers
{
    // Shared bearer-token resolution for every authenticated controller in this app.
    // Mirrors CMS's HomeController.xUID() (Authorization header -> tokenAuth), but
    // this app has no session/UserToken fallback since there's no ASP.NET Session here.
    public abstract class MailboxControllerBase : Controller
    {
        // Returns 0 for a missing/invalid/expired token — callers MUST treat 0 as
        // "not authenticated" and fail closed, never as a valid UID.
        protected int CurrentUID()
        {
            string token = "";
            if (Request.Headers.TryGetValue(HeaderNames.Authorization, out var headerAuth))
            {
                var parts = headerAuth.FirstOrDefault()?.Split(' ');
                token = (parts != null && parts.Length > 1) ? parts[1] : "";
            }

            var uidStr = TokenGenerator.ValidateAndGetUID(token, out _);
            return int.TryParse(uidStr, out var uid) ? uid : 0;
        }

        // The account the person logged in as (the token's "root" claim, sql/053); 0 when
        // not authenticated.
        protected int RootUID()
        {
            string token = "";
            if (Request.Headers.TryGetValue(HeaderNames.Authorization, out var headerAuth))
            {
                var parts = headerAuth.FirstOrDefault()?.Split(' ');
                token = (parts != null && parts.Length > 1) ? parts[1] : "";
            }

            var uidStr = TokenGenerator.ValidateAndGetUID(token, out _, out var rootStr);
            if (!int.TryParse(uidStr, out var uid) || uid == 0) return 0;
            return int.TryParse(rootStr, out var root) && root > 0 ? root : uid;
        }

        // The caller's company accounts (same email + same network, sql/053), always
        // computed from the login account. Includes the login account itself.
        protected System.Collections.Generic.List<int> LinkedAccountUIDs()
        {
            var list = new System.Collections.Generic.List<int>();
            int root = RootUID();
            if (root == 0) return list;
            var dat = DB.GetDB("select UID from dbo.MBX_LinkedAccounts(@uid)", root);
            if (dat.Columns.Contains("err") || !dat.Columns.Contains("UID")) { list.Add(root); return list; }
            foreach (System.Data.DataRow r in dat.Rows)
                if (int.TryParse(r["UID"]?.ToString(), out var u) && u > 0 && !list.Contains(u)) list.Add(u);
            if (!list.Contains(root)) list.Add(root);
            return list;
        }

        // An account the caller asked to act as for one request (?account=): honoured only
        // when it is one of their linked accounts; otherwise 0. accountUID 0 = the
        // session's own account.
        protected int ResolveAccount(int accountUID)
        {
            int uid = CurrentUID();
            if (uid == 0) return 0;
            if (accountUID <= 0 || accountUID == uid) return uid;
            return LinkedAccountUIDs().Contains(accountUID) ? accountUID : 0;
        }
    }
}

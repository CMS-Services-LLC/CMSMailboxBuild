using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace CMSMailbox.Controllers
{
    // "Attach files > From CMS files" (John, 2026-12-01). The list is the caller's own CMS files
    // (NEO_GetFiles8, the same list CMS's Documents page loads, which also refreshes the cache
    // Neo_GetFile checks). The file to attach is built by CMSNEO's /MailboxCmsFile (GemBox lives
    // there): the file itself, a record PDF, a notes PDF, or a zip. The call carries a freshly
    // minted one-off token for THIS user, as the exam Zip proxy does, and CMSNEO re-checks access.
    // The browser then attaches what comes back through the normal upload (same type/size limits).
    public class CmsFilesController : MailboxControllerBase
    {
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ILogger<CmsFilesController> _logger;

        public CmsFilesController(IHttpClientFactory httpClientFactory, ILogger<CmsFilesController> logger)
        {
            _httpClientFactory = httpClientFactory;
            _logger = logger;
        }

        [HttpGet("cms-files")]
        public IActionResult List()
        {
            int uid = CurrentUID();
            if (uid == 0) return Unauthorized();

            var dat = DB.GetDB("exec NEO_GetFiles8 @uid", uid);
            if (dat.Columns.Contains("err") || !dat.Columns.Contains("FID")) return Content("[]", "application/json");

            string Col(DataRow r, string c) => dat.Columns.Contains(c) && r[c] != DBNull.Value ? r[c].ToString() : "";
            // One row per file per folder it sits in (a file can be in more than one), so the
            // picker can draw CMS's folder tree: FdrIDs "1,2,3" with Map "Root/Sub/Folder" (zUserFolders).
            var seen = new HashSet<string>();
            var rows = new List<object>();
            foreach (DataRow r in dat.Rows)
            {
                if (!int.TryParse(Col(r, "FID"), out int fid) || fid == 0 || !seen.Add(fid + "|" + Col(r, "FdrIDs"))) continue;
                int.TryParse(Col(r, "Attachments"), out int atts);
                rows.Add(new
                {
                    FID = fid,
                    FileName = Col(r, "FileName"),
                    Dynamic = fid < 0 || Col(r, "Type") == "Dynamic",
                    Folder = Col(r, "Folder"),
                    FdrIDs = Col(r, "FdrIDs"),
                    Map = Col(r, "Map"),
                    Company = Col(r, "Company"),
                    HasNotes = Col(r, "NID") != "",
                    Attachments = fid < 0 ? atts : 0
                });
            }
            return Content(JsonConvert.SerializeObject(rows), "application/json");
        }

        [HttpGet("cms-files/{fid:int}/attachment")]
        public async Task<IActionResult> Attachment(int fid, bool notes = false, bool attachments = false)
        {
            int uid = CurrentUID();
            if (uid == 0) return Unauthorized();
            if (fid == 0 || string.IsNullOrEmpty(DB.CmsUrl)) return NotFound();

            var mint = DB.GetDB("exec NEO_GetUserToken @uid", uid);
            string token = (mint.Rows.Count > 0 && mint.Columns.Contains("Token")) ? mint.Rows[0]["Token"].ToString() : null;
            if (string.IsNullOrEmpty(token)) { _logger.LogWarning("cms file: NEO_GetUserToken returned no token"); return NotFound(); }

            using var content = new MultipartFormDataContent
            {
                { new StringContent(token), "token" },
                { new StringContent(fid.ToString()), "fid" },
                { new StringContent(notes ? "true" : "false"), "notes" },
                { new StringContent(attachments && fid < 0 ? "true" : "false"), "attachments" }
            };
            var client = _httpClientFactory.CreateClient("CmsProxy");
            client.Timeout = TimeSpan.FromMinutes(3);
            HttpResponseMessage resp;
            try { resp = await client.PostAsync(DB.CmsUrl.TrimEnd('/') + "/MailboxCmsFile", content); }
            catch (Exception ex) { _logger.LogWarning("cms file: request to CMSNEO threw {Reason}", ex.GetType().Name + ": " + ex.Message); return NotFound(); }
            if (!resp.IsSuccessStatusCode) { _logger.LogWarning("cms file: CMSNEO responded {Status}", (int)resp.StatusCode); return NotFound(); }

            var bytes = await resp.Content.ReadAsByteArrayAsync();
            string ct = resp.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
            string name = resp.Content.Headers.ContentDisposition?.FileNameStar ?? resp.Content.Headers.ContentDisposition?.FileName?.Trim('"');
            DB.GetDB("exec insertAction @uid, @title, @sp, @params, @results", uid, new Newtonsoft.Json.Linq.JObject
            {
                ["title"] = "MailboxAttachCmsFile",
                ["sp"] = "MailboxCmsFile",
                ["params"] = "fid=" + fid + ",notes=" + notes + ",attachments=" + attachments,
                ["results"] = (name ?? "") + " " + bytes.Length + " bytes"
            }.ToString());
            return File(bytes, ct, string.IsNullOrEmpty(name) ? "CMS file" : name);
        }
    }
}

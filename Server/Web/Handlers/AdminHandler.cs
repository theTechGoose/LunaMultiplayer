using Newtonsoft.Json;
using Server.Settings.Structures;
using Server.System;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using uhttpsharp;

namespace Server.Web.Handlers
{
    /// <summary>
    /// Serves the admin web app and its api:
    /// GET  /admin                     -> html page
    /// GET  /admin/api/list            -> mod store contents as json
    /// POST /admin/api/upload?path=x   -> add raw body bytes as a file (path is GameData relative, url encoded)
    /// POST /admin/api/delete?path=x   -> remove a file from the store
    /// POST /admin/api/regenerate      -> rewrite LMPModControl.xml from the store
    /// When an admin password is set in GeneralSettings.xml, api calls (and the page itself)
    /// require it via the X-LMP-Admin header or an adminPassword query parameter
    /// </summary>
    public class AdminHandler : IHttpRequestHandler
    {
        private static readonly Lazy<string> AdminPage = new(LoadAdminPage);

        public Task Handle(IHttpContext context, Func<Task> nextHandler)
        {
            var parameters = context.Request.RequestParameters;

            //parameters[0] == "admin". A plain GET /admin serves the page
            if (parameters.Length == 1)
            {
                context.Response = StreamHttpResponse.Create(new MemoryStream(Encoding.UTF8.GetBytes(AdminPage.Value)), HttpResponseCode.Ok, "text/html; charset=utf-8");
                return Task.CompletedTask;
            }

            if (parameters.Length >= 3 && string.Equals(parameters[1], "api", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsAuthorized(context.Request))
                {
                    RespondJson(context, HttpResponseCode.Forbidden, new { error = "Invalid admin password" });
                    return Task.CompletedTask;
                }

                switch (parameters[2].ToLowerInvariant())
                {
                    case "list":
                        HandleList(context);
                        return Task.CompletedTask;
                    case "upload":
                        HandleUpload(context);
                        return Task.CompletedTask;
                    case "delete":
                        HandleDelete(context);
                        return Task.CompletedTask;
                    case "regenerate":
                        ModStoreSystem.RegenerateModControl();
                        RespondJson(context, HttpResponseCode.Ok, new { ok = true });
                        return Task.CompletedTask;
                }
            }

            RespondJson(context, HttpResponseCode.NotFound, new { error = "Not found" });
            return Task.CompletedTask;
        }

        private static bool IsAuthorized(IHttpRequest request)
        {
            var adminPassword = GeneralSettings.SettingsStore.AdminPassword;
            if (string.IsNullOrEmpty(adminPassword))
                return true;

            if (request.Headers.TryGetByName("X-LMP-Admin", out var headerValue) && headerValue == adminPassword)
                return true;

            return request.QueryString != null && request.QueryString.TryGetByName("adminPassword", out var queryValue) && queryValue == adminPassword;
        }

        private static void HandleList(IHttpContext context)
        {
            var files = ModStoreSystem.Manifest.Files
                .OrderBy(f => f.FilePath, StringComparer.OrdinalIgnoreCase)
                .Select(f => new { path = f.FilePath, sha = f.Sha, size = f.Size })
                .ToArray();

            var mandatory = ModFileSystem.ModControl?.MandatoryPlugins?.Select(p => p.FilePath).ToArray() ?? Array.Empty<string>();

            RespondJson(context, HttpResponseCode.Ok, new
            {
                serverName = GeneralSettings.SettingsStore.ServerName,
                passwordRequired = !string.IsNullOrEmpty(GeneralSettings.SettingsStore.AdminPassword),
                modpackPort = WebsiteSettings.SettingsStore.EnableWebsite ? WebsiteSettings.SettingsStore.Port : 0,
                files,
                mandatoryPlugins = mandatory
            });
        }

        private static void HandleUpload(IHttpContext context)
        {
            var relativePath = GetQueryParameter(context.Request, "path");
            var body = context.Request.Post?.Raw;

            if (string.IsNullOrEmpty(relativePath) || body == null || body.Length == 0)
            {
                RespondJson(context, HttpResponseCode.BadRequest, new { error = "Missing path parameter or file body" });
                return;
            }

            //The body is base64 (uhttpsharp reads POST bodies as UTF-8 text, so raw binary would be
            //corrupted). Decode it back to the original bytes
            byte[] fileBytes;
            try
            {
                fileBytes = Convert.FromBase64String(Encoding.ASCII.GetString(body).Trim());
            }
            catch (FormatException)
            {
                RespondJson(context, HttpResponseCode.BadRequest, new { error = "Body was not valid base64" });
                return;
            }

            var entry = ModStoreSystem.AddFile(Uri.UnescapeDataString(relativePath), fileBytes);
            if (entry == null)
            {
                RespondJson(context, HttpResponseCode.BadRequest, new { error = "File rejected: invalid path, protected folder or forbidden extension" });
                return;
            }

            RespondJson(context, HttpResponseCode.Ok, new { ok = true, path = entry.FilePath, sha = entry.Sha, size = entry.Size });
        }

        private static void HandleDelete(IHttpContext context)
        {
            var relativePath = GetQueryParameter(context.Request, "path");
            if (string.IsNullOrEmpty(relativePath) || !ModStoreSystem.RemoveFile(Uri.UnescapeDataString(relativePath)))
            {
                RespondJson(context, HttpResponseCode.BadRequest, new { error = "File not found in store" });
                return;
            }

            RespondJson(context, HttpResponseCode.Ok, new { ok = true });
        }

        private static string GetQueryParameter(IHttpRequest request, string name)
        {
            return request.QueryString != null && request.QueryString.TryGetByName(name, out var value) ? value : null;
        }

        private static void RespondJson(IHttpContext context, HttpResponseCode code, object payload)
        {
            var json = JsonConvert.SerializeObject(payload);
            context.Response = StreamHttpResponse.Create(new MemoryStream(Encoding.UTF8.GetBytes(json)), code, "application/json; charset=utf-8");
        }

        private static string LoadAdminPage()
        {
            var assembly = Assembly.GetExecutingAssembly();
            var resourceName = assembly.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("admin.html", StringComparison.OrdinalIgnoreCase));
            if (resourceName == null)
                return "<html><body>admin.html resource missing from server build</body></html>";

            using var stream = assembly.GetManifestResourceStream(resourceName);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
    }
}

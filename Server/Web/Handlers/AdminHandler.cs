using Newtonsoft.Json;
using Server.Settings.Structures;
using Server.System;
using System;
using System.IO;
using System.Linq;
using System.Net;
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
            //The admin surface can push mods (i.e. code) to connected clients, so by default it only
            //answers requests from this same machine. Remote clients still reach /modpack for downloads;
            //this only gates /admin. Opt out with WebsiteSettings.AllowRemoteAdmin
            if (!WebsiteSettings.SettingsStore.AllowRemoteAdmin && !IsLocalRequest(context))
            {
                //404 rather than 403 so a port scan from outside doesn't even reveal the admin exists
                context.Response = StreamHttpResponse.Create(new MemoryStream(Encoding.UTF8.GetBytes("Not found")), HttpResponseCode.NotFound, "text/plain");
                return Task.CompletedTask;
            }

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
                    case "toggle":
                        HandleToggle(context);
                        return Task.CompletedTask;
                    case "toggleall":
                        var enabledAll = string.Equals(GetQueryParameter(context.Request, "enabled"), "true", StringComparison.OrdinalIgnoreCase);
                        ModStoreSystem.SetAllModsEnabled(enabledAll);
                        RespondJson(context, HttpResponseCode.Ok, new { ok = true, enabled = enabledAll });
                        return Task.CompletedTask;
                }
            }

            RespondJson(context, HttpResponseCode.NotFound, new { error = "Not found" });
            return Task.CompletedTask;
        }

        /// <summary>
        /// True when the request originates from this same machine. Handles IPv4 loopback (127.0.0.0/8),
        /// IPv6 loopback (::1) and IPv4-mapped-IPv6 loopback (::ffff:127.0.0.1)
        /// </summary>
        private static bool IsLocalRequest(IHttpContext context)
        {
            if (!(context.RemoteEndPoint is IPEndPoint endpoint))
                return false;

            var address = endpoint.Address;
            if (IPAddress.IsLoopback(address))
                return true;

            return address.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(address.MapToIPv4());
        }

        private static bool IsAuthorized(IHttpRequest request)
        {
            //Admin access uses the same credential as connecting to the server: the join password.
            //A public server (no join password) needs none. Combined with the localhost-only default
            //in Handle(), that means: on this machine, whatever password lets you join also lets you admin
            var serverPassword = GeneralSettings.SettingsStore.Password;
            if (string.IsNullOrEmpty(serverPassword))
                return true;

            if (request.Headers.TryGetByName("X-LMP-Admin", out var headerValue) && headerValue == serverPassword)
                return true;

            return request.QueryString != null && request.QueryString.TryGetByName("adminPassword", out var queryValue) && queryValue == serverPassword;
        }

        private static void HandleList(IHttpContext context)
        {
            var files = ModStoreSystem.Manifest.Files
                .OrderBy(f => f.FilePath, StringComparer.OrdinalIgnoreCase)
                .Select(f => new { path = f.FilePath, sha = f.Sha, size = f.Size })
                .ToArray();

            var mandatory = ModFileSystem.ModControl?.MandatoryPlugins?.Select(p => p.FilePath).ToArray() ?? Array.Empty<string>();

            var catalog = ModStoreSystem.GetCatalogSummary()
                .Select(m => new { name = m.Name, enabled = m.Enabled, description = m.Description, ckan = !string.IsNullOrEmpty(m.CkanIdentifiers), fileCount = m.FileCount, totalBytes = m.TotalBytes })
                .ToArray();

            RespondJson(context, HttpResponseCode.Ok, new
            {
                serverName = GeneralSettings.SettingsStore.ServerName,
                passwordRequired = !string.IsNullOrEmpty(GeneralSettings.SettingsStore.Password),
                modpackPort = WebsiteSettings.SettingsStore.EnableWebsite ? WebsiteSettings.SettingsStore.Port : 0,
                catalog,
                files,
                mandatoryPlugins = mandatory
            });
        }

        private static void HandleToggle(IHttpContext context)
        {
            var name = GetQueryParameter(context.Request, "name");
            var enabledStr = GetQueryParameter(context.Request, "enabled");
            if (string.IsNullOrEmpty(name) || enabledStr == null)
            {
                RespondJson(context, HttpResponseCode.BadRequest, new { error = "Missing name or enabled parameter" });
                return;
            }

            var enabled = string.Equals(enabledStr, "true", StringComparison.OrdinalIgnoreCase);
            if (!ModStoreSystem.SetModEnabled(Uri.UnescapeDataString(name), enabled))
            {
                RespondJson(context, HttpResponseCode.BadRequest, new { error = "Mod not found in catalog" });
                return;
            }

            RespondJson(context, HttpResponseCode.Ok, new { ok = true, name, enabled });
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

            //Optional mod tag: groups this file under a catalog mod that can be toggled on/off
            var modName = GetQueryParameter(context.Request, "mod");
            if (!string.IsNullOrEmpty(modName))
            {
                modName = Uri.UnescapeDataString(modName);
                ModStoreSystem.EnsureCatalogEntry(modName);
            }

            var entry = ModStoreSystem.AddFile(Uri.UnescapeDataString(relativePath), fileBytes, modName ?? "");
            if (entry == null)
            {
                RespondJson(context, HttpResponseCode.BadRequest, new { error = "File rejected: invalid path, protected folder or forbidden extension" });
                return;
            }

            RespondJson(context, HttpResponseCode.Ok, new { ok = true, path = entry.FilePath, sha = entry.Sha, size = entry.Size, mod = entry.Mod });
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

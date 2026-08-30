using Server.System;
using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using uhttpsharp;

namespace Server.Web.Handlers
{
    /// <summary>
    /// Game client facing endpoints used by the mod sync:
    /// GET /modpack/manifest       -> manifest as XML (LunaXmlSerializer format)
    /// GET /modpack/file/[sha]     -> raw bytes of a stored file
    /// </summary>
    public class ModpackHandler : IHttpRequestHandler
    {
        public Task Handle(IHttpContext context, Func<Task> nextHandler)
        {
            var parameters = context.Request.RequestParameters;

            //parameters[0] == "modpack" (consumed by the router), so the action starts at index 1
            if (parameters.Length >= 2 && string.Equals(parameters[1], "manifest", StringComparison.OrdinalIgnoreCase))
            {
                var xml = ModStoreSystem.GetManifestXml();
                context.Response = StreamHttpResponse.Create(new MemoryStream(Encoding.UTF8.GetBytes(xml)), HttpResponseCode.Ok, "application/xml; charset=utf-8");
                return Task.CompletedTask;
            }

            if (parameters.Length >= 3 && string.Equals(parameters[1], "file", StringComparison.OrdinalIgnoreCase))
            {
                var sha = Uri.UnescapeDataString(parameters[2]);
                var bytes = ModStoreSystem.GetFileBySha(sha);
                if (bytes != null)
                {
                    context.Response = StreamHttpResponse.Create(new MemoryStream(bytes), HttpResponseCode.Ok, "application/octet-stream");
                    return Task.CompletedTask;
                }
            }

            context.Response = StreamHttpResponse.Create(new MemoryStream(Encoding.UTF8.GetBytes("Not found")), HttpResponseCode.NotFound, "text/plain");
            return Task.CompletedTask;
        }
    }
}

using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Microsoft.Net.Http.Headers;

namespace Factory.Api.Startup;

/// <summary>
/// The built UI (<c>npm run build:api</c>) served by the Factory API itself (T-022), so a local factory is one process
/// on one port. Paths that are not files and not under <c>/api</c> get <c>index.html</c>: the UI routes them itself.
/// </summary>
public static class WebUi
{
    /// <summary>Whether the folder holds a built UI.</summary>
    public static bool IsBuilt(string? root) =>
        !string.IsNullOrWhiteSpace(root) && File.Exists(Path.Combine(root, "index.html"));

    /// <param name="signedIn">
    /// Server mode: the files are only for signed-in users, so no shared cache may keep them (<c>private</c>, T-025).
    /// </param>
    public static WebApplication MapFactoryWeb(this WebApplication app, string? root, bool signedIn = false)
    {
        if (!IsBuilt(root))
        {
            return app;
        }

        var files = new PhysicalFileProvider(Path.GetFullPath(root!));
        var options = new StaticFileOptions
        {
            FileProvider = files,
            ContentTypeProvider = new FileExtensionContentTypeProvider(),
            OnPrepareResponse = context =>
            {
                // Vite puts a content hash into every name under assets/. The rest (index.html) is never cached: its
                // validators come from size and time, so a rebuild could revalidate a page that names deleted bundles.
                var headers = context.Context.Response.Headers;
                if (context.Context.Request.Path.StartsWithSegments("/assets"))
                {
                    headers[HeaderNames.CacheControl] = $"{(signedIn ? "private" : "public")}, max-age=31536000, immutable";
                }
                else
                {
                    headers[HeaderNames.CacheControl] = "no-store";
                    headers.Remove(HeaderNames.ETag);
                    headers.Remove(HeaderNames.LastModified);
                }
            },
        };

        // Nothing under /api comes from the build, even if it happens to hold such a file.
        app.UseWhen(context => !context.Request.Path.StartsWithSegments("/api"), web =>
        {
            web.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
            web.UseStaticFiles(options);
        });
        app.MapFallbackToFile("{*path:nonfile:regex(^(?!api(/|$)).*$)}", "index.html", options);
        return app;
    }
}

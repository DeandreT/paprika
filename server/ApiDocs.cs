using Swashbuckle.AspNetCore.SwaggerUI;

namespace paprika;

internal static class ApiDocs
{
    public static void MapApiDocs(this WebApplication app)
    {
        var readMethods = new[] { HttpMethods.Get, HttpMethods.Head };
        app.MapMethods("/docs", readMethods, (HttpRequest request) =>
                Results.Redirect(request.Path.Value!.EndsWith('/') ? "../api/docs/" : "api/docs/")
            )
            .ExcludeFromDescription();

        // Endpoint routing lets the UI own its assets ahead of the API and SPA fallbacks.
        // Under /api the existing shared session cookie and identity middleware apply.
        app.MapSwaggerUI("api/docs", options =>
            {
                options.DocumentTitle = "Paprika API documentation";
                options.SwaggerEndpoint("../../openapi/v1.json", "Paprika API v1");
                options.ConfigObject.ValidatorUrl = null;
                options.SupportedSubmitMethods();
                options.EnableFilter();
                options.CacheLifetime = null;
            })
            .WithMetadata(new HttpMethodMetadata(readMethods), new OperationsScopedPermission())
            .ExcludeFromDescription();
    }
}

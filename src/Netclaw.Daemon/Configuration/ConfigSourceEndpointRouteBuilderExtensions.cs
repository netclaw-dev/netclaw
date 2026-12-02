// -----------------------------------------------------------------------
// <copyright file="ConfigSourceEndpointRouteBuilderExtensions.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Netclaw.Actors.Channels;
using Netclaw.Configuration;
using Netclaw.Security;

namespace Netclaw.Daemon.Configuration;

/// <summary>
/// The read-only configuration source report. It names the layer that supplies each key in the
/// live daemon configuration. Only the daemon can answer this question, because the daemon
/// environment (systemd <c>daemon.env</c>, Docker) differs from the shell of the CLI.
/// </summary>
public static class ConfigSourceEndpointRouteBuilderExtensions
{
    public static IEndpointRouteBuilder MapConfigSourceEndpoints(this IEndpointRouteBuilder app)
    {
        var routes = app.MapGroup("/api/config")
            .WithTags("Configuration")
            .RequireAuthorization();

        routes.MapGet("", Results<Ok<ConfigSourceReport.Response>, ProblemHttpResult> (
            IConfiguration configuration,
            NetclawConfigurationLayers layers,
            ClaimsPrincipalMapper mapper,
            HttpContext httpContext) =>
        {
            if (!IsOperator(mapper, httpContext))
                return OperatorRequired();

            return TypedResults.Ok(ConfigSourceReportBuilder.Build(RequireRoot(configuration), layers));
        })
        .WithName("GetConfigSourceReport")
        .WithSummary("List each configuration key and the layer that supplies it. Secret values are never returned.");

        // The key is a query value, not a route value: ASP.NET Core does not decode %2F in a
        // route value, so a key that contains "/" would not match.
        routes.MapGet("/entry", Results<Ok<ConfigSourceReport.Entry>, NotFound<ConfigSourceReport.KeyNotFound>, ProblemHttpResult> (
            [FromQuery] string? key,
            IConfiguration configuration,
            NetclawConfigurationLayers layers,
            ClaimsPrincipalMapper mapper,
            HttpContext httpContext) =>
        {
            if (!IsOperator(mapper, httpContext))
                return OperatorRequired();

            if (string.IsNullOrWhiteSpace(key))
            {
                return TypedResults.Problem(
                    detail: "The query parameter 'key' is required, for example /api/config/entry?key=Slack:Enabled.",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var entry = ConfigSourceReportBuilder.Build(RequireRoot(configuration), layers).Entries
                .FirstOrDefault(candidate => string.Equals(candidate.Key, key, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                return TypedResults.NotFound(new ConfigSourceReport.KeyNotFound
                {
                    Key = key,
                    Error = $"No configuration layer sets '{key}'.",
                });
            }

            return TypedResults.Ok(entry);
        })
        .WithName("GetConfigSourceEntry")
        .WithSummary("Get the layer that supplies one configuration key. Secret values are never returned.");

        return app;
    }

    // The report shows where each credential lives and what the daemon runs with, so only the
    // Operator may read it. An authenticated paired device without the Operator claim is refused.
    private static bool IsOperator(ClaimsPrincipalMapper mapper, HttpContext httpContext)
        => mapper.Map(httpContext.User).Principal is PrincipalClassification.Operator;

    private static ProblemHttpResult OperatorRequired()
        => TypedResults.Problem(
            detail: "Reading the configuration source report requires Operator authority.",
            statusCode: StatusCodes.Status403Forbidden);

    // The host configuration is a ConfigurationManager, which is a root. Anything else is a
    // wiring defect, and the report must not guess the providers.
    private static IConfigurationRoot RequireRoot(IConfiguration configuration)
        => configuration as IConfigurationRoot
           ?? throw new InvalidOperationException(
               $"The daemon configuration is a {configuration.GetType().Name}, not an IConfigurationRoot. The source report cannot read its providers.");
}

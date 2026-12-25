using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

namespace TelephonyCallService;

public sealed class CdrEndpoint
{
    public sealed record Summary(int Saved, int Ignored);

    public static async Task<IResult> Receive(HttpContext context, SessionRepository repo,
        ILogger<CdrEndpoint> log, CancellationToken cancellationToken)
    {
        var limit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (limit is { IsReadOnly: false })
            limit.MaxRequestBodySize = 2 * 1024 * 1024;

        JsonDocument doc;
        try
        {
            doc = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: cancellationToken);
        }
        catch (JsonException)
        {
            log.LogWarning("CDR invalid JSON");
            return Results.BadRequest(new { error = "Expected a JSON record or batch" });
        }

        var batch = new CdrEndpoint();
        using (doc)
        {
            if (doc.RootElement.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object))
                return Results.BadRequest(new { error = "Expected a JSON record or batch" });
            batch.Collect(doc.RootElement);
        }

        var saved = repo.SaveCdr(batch.records);
        var ignored = batch.filtered + batch.incomplete;
        log.LogInformation(
            "CDR saved={Saved} ignored={Ignored} filtered={Filtered} incomplete={Incomplete}",
            saved, ignored, batch.filtered, batch.incomplete);
        if (saved == 0 && ignored == 0)
            log.LogWarning("CDR no recognized records; check JSON SBC field titles");
        return Results.Ok(new Summary(saved, ignored));
    }

    private readonly List<(string Xi, string From)> records = [];
    private int filtered;
    private int incomplete;

    // Each JSON object represents at most one leg. Never combine fields across records.
    private void Collect(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in node.EnumerateArray()) Collect(child);
            return;
        }
        if (node.ValueKind != JsonValueKind.Object) return;

        string? reportType = null, ipGroup = null, contact = null, from = null;
        foreach (var field in node.EnumerateObject())
        {
            if (field.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
            {
                Collect(field.Value);
                continue;
            }
            var value = field.Value.ValueKind == JsonValueKind.String ? field.Value.GetString()?.Trim() : null;
            switch (field.Name.ToLowerInvariant())
            {
                case "reporttype": reportType = value; break;
                case "ipgroup": ipGroup = value; break;
                case "contact": contact = value; break;
                case "from": from = value; break;
            }
        }

        if (reportType is null && ipGroup is null && contact is null && from is null) return;
        if (!string.Equals(reportType, "CALL_CONNECT", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(ipGroup, "ACS", StringComparison.OrdinalIgnoreCase))
        {
            filtered++;
            return;
        }

        var xi = ContactParser.ExtractHeaderXi(contact ?? "");
        if (xi is null || string.IsNullOrEmpty(from) || from == "-" ||
            from.Contains('\r') || from.Contains('\n'))
        {
            incomplete++;
            return;
        }
        records.Add((xi, from));
    }
}

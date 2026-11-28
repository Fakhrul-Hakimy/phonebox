using System.Globalization;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// Narrow write path from the phone panel: updates the region and place (and mode/method) of one Prayer times widget.
/// Never touches soundFile, lockPc, or lockMinutes so a remote phone cannot disable the PC prayer lock.
/// </summary>
public static class PrayerLocationEdit
{
    public const int MaxFieldLength = 100;

    public sealed record Result(int Status, string? Error = null, string? Version = null);

    public static Result Apply(
        ConfigStore cfg,
        string pageId,
        string widgetId,
        string? mode,
        string? region,
        string? place,
        string? method = null,
        long? expectedVersion = null)
    {
        var cleanMode = (mode ?? "").Trim().ToLowerInvariant();
        if (cleanMode is not ("malaysia" or "global"))
            return new(400, "mode must be malaysia or global");

        var cleanRegion = (region ?? "").Trim();
        var cleanPlace = (place ?? "").Trim();
        var cleanMethod = (method ?? "").Trim();

        if (cleanPlace.Length == 0 || cleanPlace.Length > MaxFieldLength)
            return new(400, "place is required");
        if (cleanRegion.Length > MaxFieldLength)
            return new(400, "region is too long");
        if (cleanMethod.Length > 10 || (cleanMethod.Length > 0 && !cleanMethod.All(char.IsAsciiDigit)))
            return new(400, "invalid calculation method");

        if (cleanMode == "malaysia")
        {
            var zone = PrayerCatalog.FindMalaysiaZone(cleanPlace);
            if (zone is null) return new(400, "unknown Malaysia JAKIM zone");
            cleanPlace = zone.Code;
            cleanRegion = zone.Region;
            cleanMethod = "";
        }
        else if (cleanRegion.Length == 0)
        {
            return new(400, "region is required for global mode");
        }

        var version = expectedVersion ?? cfg.Version;
        var json = JsonSerializer.Serialize(cfg.Get(), ConfigStore.WriteOpts);
        var copy = JsonSerializer.Deserialize<AgentConfig>(json, ConfigStore.ReadOpts);
        var page = copy?.Pages?.FirstOrDefault(p => p.Id == pageId);
        if (page is null) return new(404, "widget not found");

        // Supports both top-level prayer widgets and prayer cards inside a Smart Stack ("stackId:cardId").
        var colon = widgetId.IndexOf(':');
        if (colon > 0)
        {
            var stackId = widgetId[..colon];
            var cardId = widgetId[(colon + 1)..];
            var stack = page.Widgets?.FirstOrDefault(w => w.Id == stackId && w.Type == "stack");
            if (stack?.Options is null || !stack.Options.TryGetValue("widgets", out var rawWidgets))
                return new(404, "widget not found");
            var cards = JsonSerializer.Deserialize<List<Dictionary<string, JsonElement>>>(rawWidgets.GetRawText());
            Dictionary<string, JsonElement>? card = null;
            if (cards is not null)
            {
                for (var i = 0; i < cards.Count; i++)
                {
                    var c = cards[i];
                    var effectiveId = c.TryGetValue("id", out var idEl) && idEl.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(idEl.GetString())
                        ? idEl.GetString()
                        : "card-" + i;
                    var isPrayer = c.TryGetValue("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String && typeEl.GetString() == "prayer";
                    if (isPrayer && effectiveId == cardId)
                    {
                        card = c;
                        break;
                    }
                }
            }
            if (card is null) return new(404, "widget not found");

            var opts = card.TryGetValue("options", out var optEl) && optEl.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(optEl.GetRawText()) ?? []
                : [];
            opts["mode"] = JsonSerializer.SerializeToElement(cleanMode);
            opts["region"] = JsonSerializer.SerializeToElement(cleanRegion);
            opts["place"] = JsonSerializer.SerializeToElement(cleanPlace);
            opts["method"] = JsonSerializer.SerializeToElement(cleanMethod);
            card["options"] = JsonSerializer.SerializeToElement(opts);
            stack.Options["widgets"] = JsonSerializer.SerializeToElement(cards);
        }
        else
        {
            var widget = page.Widgets?.FirstOrDefault(w => w.Id == widgetId);
            if (widget is null) return new(404, "widget not found");
            if (widget.Type != "prayer") return new(400, "option not allowed");

            widget.Set("mode", cleanMode);
            widget.Set("region", cleanRegion);
            widget.Set("place", cleanPlace);
            widget.Set("method", cleanMethod);
        }

        var err = cfg.Save(JsonSerializer.Serialize(copy, ConfigStore.WriteOpts), version, out var savedVersion);
        if (err == ConfigStore.Conflict) return new(409, err);
        return err is null ? new(200, null, savedVersion.ToString(CultureInfo.InvariantCulture)) : new(400, err);
    }
}

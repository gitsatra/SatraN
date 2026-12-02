using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ServiceLib.Satra;

/// <summary>
/// Whole-device fake DNS, the way Hiddify does it: the client answers A/AAAA with an address from
/// 198.18.0.0/15, so the first packet can leave immediately and the real name is resolved at the exit
/// (no poisoned answer on the local network, no DNS round-trip before every new site). The route already
/// sniffs the domain before choosing an outbound, so domain-based rules keep working.
/// Specific rules that exist in the config (private/direct/googles) run first; fakeip is the fallback.
/// </summary>
public static class FakeDns
{
    public const string Range4 = "198.18.0.0/15";

    public static string Apply(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root) return json;
            if (root["dns"] is not JsonObject dns) return json;
            var servers = dns["servers"] as JsonArray;
            if (servers == null) return json;
            if (servers.Any(s => (string?)s?["type"] == "fakeip")) return json;
            servers.Insert(0, new JsonObject
            {
                ["type"] = "fakeip",
                ["tag"] = "fakeip",
                ["inet4_range"] = Range4,
            });
            var rules = dns["rules"] as JsonArray;
            if (rules == null)
            {
                rules = [];
                dns["rules"] = rules;
            }
            var rule = new JsonObject
            {
                ["query_type"] = new JsonArray("A", "AAAA"),
                ["server"] = "fakeip",
            };
            // insert before a final catch-all rule ({"server": ...} with no conditions), which would otherwise
            // swallow every query; clash-mode rules stay in front so Direct/Global keep their meaning
            var at = -1;
            for (var i = 0; i < rules.Count; i++)
            {
                if (rules[i] is not JsonObject r) continue;
                if (r["server"] == null) continue;
                if (r.Count > 1) continue;
                at = i;
                break;
            }
            if (at < 0) rules.Add(rule); else rules.Insert(at, rule);
            return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }
        catch { return json; }
    }
}

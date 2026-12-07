using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CSharpHDL.Protocol;

/// <summary>Finite local-only schema vocabulary shared with the accepted runner. No external resolution.</summary>
public static class ClosedJsonSchema
{
    public static void EnsureSupported(JsonElement schema)
    {
        string[] allowed = ["$schema", "$id", "$defs", "$ref", "type", "oneOf", "const", "enum", "properties", "required", "additionalProperties", "propertyNames", "maxProperties", "items", "minItems", "maxItems", "uniqueItems", "minLength", "maxLength", "pattern", "minimum", "maximum"];
        foreach (var property in schema.EnumerateObject())
        {
            if (!allowed.Contains(property.Name, StringComparer.Ordinal)) throw CanonicalJson.Error("Schema", "Unsupported bundled schema vocabulary.");
            if (property.Name is "$defs" or "properties") foreach (var child in property.Value.EnumerateObject()) EnsureSupported(child.Value);
            if (property.Name == "oneOf") foreach (var child in property.Value.EnumerateArray()) EnsureSupported(child);
            if (property.Name is "items" or "propertyNames" or "additionalProperties" && property.Value.ValueKind == JsonValueKind.Object) EnsureSupported(property.Value);
        }
    }

    public static bool Matches(JsonElement value, JsonElement schema, JsonElement root)
    {
        if (schema.TryGetProperty("$ref", out var reference))
        {
            string name = reference.GetString()!;
            if (!name.StartsWith("#/$defs/", StringComparison.Ordinal)) throw CanonicalJson.Error("Schema", "External schema resolution is unsupported.");
            return Matches(value, root.GetProperty("$defs").GetProperty(name[8..]), root);
        }
        if (schema.TryGetProperty("oneOf", out var alternatives))
            return alternatives.EnumerateArray().Count(s => Matches(value, s, root)) == 1;
        if (schema.TryGetProperty("const", out var constant) && CanonicalJson.Canonical(value) != CanonicalJson.Canonical(constant)) return false;
        if (schema.TryGetProperty("enum", out var values) && !values.EnumerateArray().Any(x => CanonicalJson.Canonical(x) == CanonicalJson.Canonical(value))) return false;
        if (schema.TryGetProperty("type", out var types))
        {
            bool Is(string type) => type switch
            {
                "object" => value.ValueKind == JsonValueKind.Object, "array" => value.ValueKind == JsonValueKind.Array,
                "string" => value.ValueKind == JsonValueKind.String, "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "null" => value.ValueKind == JsonValueKind.Null, "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _), _ => false
            };
            if (types.ValueKind == JsonValueKind.Array ? !types.EnumerateArray().Any(t => Is(t.GetString()!)) : !Is(types.GetString()!)) return false;
        }
        if (value.ValueKind == JsonValueKind.Object)
        {
            if (schema.TryGetProperty("required", out var required) && required.EnumerateArray().Any(p => !value.TryGetProperty(p.GetString()!, out _))) return false;
            if (schema.TryGetProperty("maxProperties", out var max) && value.EnumerateObject().Count() > max.GetInt32()) return false;
            foreach (var property in value.EnumerateObject())
            {
                if (schema.TryGetProperty("propertyNames", out var names) && !Matches(CanonicalJson.Parse(CanonicalJson.Quote(property.Name)), names, root)) return false;
                if (schema.TryGetProperty("properties", out var properties) && properties.TryGetProperty(property.Name, out var field))
                { if (!Matches(property.Value, field, root)) return false; }
                else if (schema.TryGetProperty("additionalProperties", out var extra))
                {
                    if (extra.ValueKind == JsonValueKind.False) return false;
                    if (extra.ValueKind == JsonValueKind.Object && !Matches(property.Value, extra, root)) return false;
                }
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            int count = value.GetArrayLength();
            if (schema.TryGetProperty("minItems", out var min) && count < min.GetInt32() || schema.TryGetProperty("maxItems", out var max) && count > max.GetInt32()) return false;
            if (schema.TryGetProperty("uniqueItems", out var unique) && unique.GetBoolean() && value.EnumerateArray().Select(v => CanonicalJson.Canonical(v)).Distinct(StringComparer.Ordinal).Count() != count) return false;
            if (schema.TryGetProperty("items", out var item) && value.EnumerateArray().Any(v => !Matches(v, item, root))) return false;
        }
        else if (value.ValueKind == JsonValueKind.String)
        {
            string text = value.GetString()!; int length = text.EnumerateRunes().Count();
            if (schema.TryGetProperty("minLength", out var min) && length < min.GetInt32() || schema.TryGetProperty("maxLength", out var max) && length > max.GetInt32()) return false;
            if (schema.TryGetProperty("pattern", out var pattern) && !Regex.IsMatch(text, pattern.GetString()!, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)) return false;
        }
        else if (value.ValueKind == JsonValueKind.Number)
        {
            long number = value.GetInt64();
            if (schema.TryGetProperty("minimum", out var min) && number < min.GetInt64() || schema.TryGetProperty("maximum", out var max) && number > max.GetInt64()) return false;
        }
        return true;
    }
}

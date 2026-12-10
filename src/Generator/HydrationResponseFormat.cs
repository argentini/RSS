using System.Text.Json;

namespace Generator;

internal static class HydrationResponseFormat
{
    public static JsonElement Value { get; } = Create();

    private static JsonElement Create()
    {
        using var document = JsonDocument.Parse("""
        {
          "type": "json_schema",
          "json_schema": {
            "name": "article_block_selection",
            "strict": true,
            "schema": {
              "type": "object",
              "properties": {
                "block_ids": {
                  "type": "array", "minItems": 1, "uniqueItems": true,
                  "items": { "type": "integer", "minimum": 0 }
                },
                "title": { "type": "string", "minLength": 1 },
                "date_published": { "type": "string", "minLength": 1 },
                "date_modified": { "type": "string", "minLength": 1 },
                "authors": {
                  "type": "array", "minItems": 1,
                  "items": {
                    "type": "object", "minProperties": 1, "additionalProperties": false,
                    "properties": {
                      "name": { "type": "string", "minLength": 1 },
                      "url": { "type": "string", "minLength": 1 },
                      "avatar": { "type": "string", "minLength": 1 }
                    }
                  }
                },
                "tags": { "type": "array", "items": { "type": "string" } }
              },
              "required": ["block_ids"],
              "additionalProperties": false
            }
          }
        }
        """);
        return document.RootElement.Clone();
    }
}

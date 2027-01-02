using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.OpenApi;

namespace Kitchen.Api;

/// <summary>
/// Reads and writes enums by name. .NET's own converter also takes a list of names and adds their numbers together,
/// which gives something that nobody asked for, or that has no name at all.
/// </summary>
public sealed class EnumNames : JsonConverterFactory
{
    private static readonly JsonStringEnumConverter Names = new(JsonNamingPolicy.CamelCase, allowIntegerValues: false);

    public override bool CanConvert(Type type) => type.IsEnum;

    public override JsonConverter CreateConverter(Type type, JsonSerializerOptions options) =>
        (JsonConverter)Activator.CreateInstance(typeof(OneName<>).MakeGenericType(type), Names.CreateConverter(type, options))!;

    /// <summary>Lists the names in the API's description, which only .NET's own converter does by itself.</summary>
    public static void Describe(OpenApiOptions api) => api.AddSchemaTransformer((schema, context, _) =>
    {
        var nullable = Nullable.GetUnderlyingType(context.JsonTypeInfo.Type);
        if ((nullable ?? context.JsonTypeInfo.Type) is not { IsEnum: true } type) return Task.CompletedTask;
        schema.Enum = [.. Enum.GetNames(type).Select(name => (JsonNode)JsonNamingPolicy.CamelCase.ConvertName(name))];
        if (nullable is not null) schema.Enum.Add(null!);
        return Task.CompletedTask;
    });

    private sealed class OneName<T>(JsonConverter<T> names) : JsonConverter<T>
    {
        public override T? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.String && reader.GetString()!.Contains(',')
                ? throw new JsonException()
                : names.Read(ref reader, type, options);

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => names.Write(writer, value, options);
    }
}

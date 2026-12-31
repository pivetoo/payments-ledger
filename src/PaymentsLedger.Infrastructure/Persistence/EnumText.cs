using System.Text.Json;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using PaymentsLedger.Domain.Ledger;

namespace PaymentsLedger.Infrastructure.Persistence;

/// <summary>Maps enums to the text stored in the database: snake_case, or the ISO code for currencies.</summary>
public static class EnumText<TEnum> where TEnum : struct, Enum
{
    private static readonly Dictionary<TEnum, string> Names = Enum.GetValues<TEnum>().ToDictionary(
        value => value,
        value => typeof(TEnum) == typeof(Currency)
            ? value.ToString()
            : JsonNamingPolicy.SnakeCaseLower.ConvertName(value.ToString()));

    private static readonly Dictionary<string, TEnum> Values = Names.ToDictionary(pair => pair.Value, pair => pair.Key);

    public static string ToText(TEnum value) => Names[value];

    public static TEnum FromText(string text) => Values[text];

    public static bool TryFromText(string? text, out TEnum value)
    {
        value = default;
        return text is not null && Values.TryGetValue(text, out value);
    }

    /// <summary>A SQL condition that only accepts the known values.</summary>
    public static string CheckSql(string column) =>
        $"{column} IN ({string.Join(", ", Names.Values.Select(name => $"'{name}'"))})";
}

public sealed class EnumTextConverter<TEnum>() : ValueConverter<TEnum, string>(
    value => EnumText<TEnum>.ToText(value),
    text => EnumText<TEnum>.FromText(text))
    where TEnum : struct, Enum;

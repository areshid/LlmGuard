using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;

namespace LlmGuard.Validation;

public sealed record OutputValidationResult(bool IsValid, IReadOnlyList<string> Errors)
{
    public static OutputValidationResult Valid { get; } = new(true, Array.Empty<string>());

    public static OutputValidationResult Invalid(params string[] errors) =>
        new(false, errors.Length == 0 ? ["Output failed validation."] : errors);

    public static OutputValidationResult Invalid(IEnumerable<string> errors) =>
        new(false, errors.ToList());
}

public interface IOutputValidator
{
    string Name { get; }
    ValueTask<OutputValidationResult> ValidateAsync(
        ChatResponse response,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Validates that a model response parses into a strongly-typed JSON payload of type <typeparamref name="T"/>
/// and satisfies optional domain/business invariants.
/// Supports both reflection-free NativeAOT deserialization via <see cref="JsonTypeInfo{T}"/> and
/// reflection-based <see cref="JsonSerializerOptions"/> for JIT applications.
/// </summary>
public sealed class JsonOutputValidator<T> : IOutputValidator where T : class
{
    private const string ReflectionAotMessage =
        "Reflection-based JSON deserialization is not compatible with trimming or NativeAOT. " +
        "Use the JsonOutputValidator(JsonTypeInfo<T>, ...) constructor with a System.Text.Json source-generated JsonSerializerContext.";

    private readonly Func<string, T?> _deserialize;
    private readonly Func<T, IEnumerable<string>>? _domainRules;

    public string Name { get; }

    /// <summary>
    /// NativeAOT- and trimming-safe constructor using a source-generated <see cref="JsonTypeInfo{T}"/>.
    /// </summary>
    public JsonOutputValidator(
        JsonTypeInfo<T> jsonTypeInfo,
        Func<T, IEnumerable<string>>? domainRules = null,
        string? name = null)
    {
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);
        _deserialize = json => JsonSerializer.Deserialize(json, jsonTypeInfo);
        _domainRules = domainRules;
        Name = name ?? $"Json<{typeof(T).Name}>";
    }

    /// <summary>
    /// Reflection-based convenience constructor for JIT applications.
    /// </summary>
    [RequiresUnreferencedCode(ReflectionAotMessage)]
    [RequiresDynamicCode(ReflectionAotMessage)]
    public JsonOutputValidator(
        Func<T, IEnumerable<string>>? domainRules = null,
        JsonSerializerOptions? jsonOptions = null,
        string? name = null)
    {
        var options = jsonOptions ?? new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNameCaseInsensitive = true
        };
        _deserialize = json => DeserializeWithReflection(json, options);
        _domainRules = domainRules;
        Name = name ?? $"Json<{typeof(T).Name}>";
    }

    public ValueTask<OutputValidationResult> ValidateAsync(
        ChatResponse response,
        CancellationToken cancellationToken = default)
    {
        var raw = response.Text;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return ValueTask.FromResult(OutputValidationResult.Invalid("Response text was empty; expected a JSON object."));
        }

        var json = ExtractJson(raw);
        T? parsed;
        try
        {
            parsed = _deserialize(json);
        }
        catch (JsonException ex)
        {
            return ValueTask.FromResult(OutputValidationResult.Invalid(
                $"Invalid JSON for {typeof(T).Name}: {ex.Message}"));
        }

        if (parsed is null)
        {
            return ValueTask.FromResult(OutputValidationResult.Invalid(
                $"Deserialized {typeof(T).Name} was null."));
        }

        if (_domainRules is not null)
        {
            var ruleErrors = _domainRules(parsed).Where(e => !string.IsNullOrWhiteSpace(e)).ToList();
            if (ruleErrors.Count > 0)
            {
                return ValueTask.FromResult(OutputValidationResult.Invalid(ruleErrors));
            }
        }

        return ValueTask.FromResult(OutputValidationResult.Valid);
    }

    public static string ExtractJson(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewline = trimmed.IndexOf('\n');
            if (firstNewline >= 0)
            {
                var body = trimmed[(firstNewline + 1)..];
                var closingFence = body.LastIndexOf("```", StringComparison.Ordinal);
                if (closingFence >= 0)
                {
                    return body[..closingFence].Trim();
                }
            }
        }

        return trimmed;
    }

    [RequiresUnreferencedCode(ReflectionAotMessage)]
    [RequiresDynamicCode(ReflectionAotMessage)]
    private static T? DeserializeWithReflection(string json, JsonSerializerOptions options) =>
        JsonSerializer.Deserialize<T>(json, options);
}

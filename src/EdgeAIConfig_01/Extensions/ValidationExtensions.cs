using System.ComponentModel.DataAnnotations;

namespace EdgeAIConfig_01.Extensions;

/// <summary>
/// Endpoint filter that runs deep/recursive DataAnnotations validation on the first matching argument of type T.
/// Fixes: ERR_001 (Minimal API skips DataAnnotations) + ERR_002 (TryValidateObject skips nested objects).
/// </summary>
public static class ValidationExtensions
{
    public static RouteHandlerBuilder WithValidation<T>(this RouteHandlerBuilder builder) where T : class
    {
        return builder.AddEndpointFilter(async (context, next) =>
        {
            var argument = context.Arguments.OfType<T>().FirstOrDefault();
            if (argument is not null)
            {
                var validationResults = new List<ValidationResult>();
                bool isValid = TryValidateObjectRecursive(argument, validationResults);

                if (!isValid)
                {
                    return Results.BadRequest(new
                    {
                        type   = "https://tools.ietf.org/html/rfc9110#section-15.5.1",
                        title  = "Validation failed",
                        status = 400,
                        errors = validationResults
                            .Where(r => r.ErrorMessage is not null)
                            .Select(r => r.ErrorMessage!)
                    });
                }
            }

            return await next(context);
        });
    }

    /// <summary>
    /// Recursively validates obj and all nested complex properties.
    /// Uses a visited set to guard against circular references.
    /// </summary>
    private static bool TryValidateObjectRecursive(
        object obj,
        List<ValidationResult> results,
        HashSet<object>? visited = null)
    {
        if (obj is null) return true;

        visited ??= new HashSet<object>(ReferenceEqualityComparer.Instance);
        if (!visited.Add(obj)) return true; // circular reference guard

        var ctx = new ValidationContext(obj);
        bool isValid = Validator.TryValidateObject(obj, ctx, results, validateAllProperties: true);

        foreach (var prop in obj.GetType().GetProperties())
        {
            if (!prop.CanRead || prop.GetIndexParameters().Length != 0) continue;

            var type = prop.PropertyType;
            // Skip primitives, strings, enums, and ALL value types (structs such as DateTime,
            // DateTimeOffset, Guid, TimeSpan, Uri) — boxing a struct creates a new heap object
            // each call, so ReferenceEqualityComparer would never detect cycles and would
            // recurse into DateTime.Date.Date... forever → StackOverflowException (ERR_002 addendum)
            if (type.IsPrimitive || type == typeof(string) || type.IsEnum || type.IsValueType)
                continue;

            var val = prop.GetValue(obj);
            if (val is null) continue;

            if (val is System.Collections.IEnumerable enumerable)
            {
                foreach (var item in enumerable)
                {
                    if (item is null || item.GetType().IsPrimitive || item is string) continue;
                    isValid &= TryValidateObjectRecursive(item, results, visited);
                }
            }
            else
            {
                isValid &= TryValidateObjectRecursive(val, results, visited);
            }
        }

        return isValid;
    }
}

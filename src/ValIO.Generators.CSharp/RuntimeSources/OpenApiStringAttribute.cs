#nullable enable
using System;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>Checks strings by Unicode scalar count and unanchored schema pattern, including empty text.</summary>
/// <param name="minLength">The minimum Unicode length or minus one.</param>
/// <param name="maxLength">The maximum Unicode length or minus one.</param>
/// <param name="pattern">The optional regular expression from the document.</param>
[AttributeUsage(AttributeTargets.Property)]
public sealed class OpenApiStringAttribute(int minLength, int maxLength, string? pattern) : ValidationAttribute
{
    /// <inheritdoc/>
    public override bool IsValid(object? value)
    {
        if (value is null)
            return true;
        if (value is not string text)
            return false;
        var length = text.EnumerateRunes().Count();
        if (length < minLength || maxLength >= 0 && length > maxLength)
            return false;
        try
        {
            return pattern is null || Regex.IsMatch(text, pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        }
        catch (Exception error) when (error is ArgumentException or RegexMatchTimeoutException)
        {
            return false;
        }
    }
}

using System.Text;

namespace DocuMind.Application.Common;

public static class Text
{
    public static string Truncate(string value, int maxLength)
    {
        if (value.Length <= maxLength)
        {
            return value;
        }
        var end = maxLength - 1;
        if (char.IsHighSurrogate(value[end - 1]))
        {
            end--;
        }
        return string.Concat(value.AsSpan(0, end).TrimEnd(), "…");
    }

    /// <summary>Reduces an untrusted upload name to a safe display name. The result is never used as a path.</summary>
    public static string SafeFileName(string? fileName)
    {
        var name = (fileName ?? "").Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];
        var clean = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            // Format characters include bidi overrides, which can disguise an extension.
            var category = char.GetUnicodeCategory(c);
            if (!char.IsControl(c) && category != System.Globalization.UnicodeCategory.Format && c is not ('<' or '>' or '"' or '|' or '?' or '*' or ':'))
            {
                clean.Append(c);
            }
        }
        name = clean.ToString().Trim().Trim('.');
        if (name.Length == 0)
        {
            throw new ValidationException("The file needs a name.");
        }
        if (name.Length > 200)
        {
            var extension = Path.GetExtension(name);
            name = string.Concat(name.AsSpan(0, 200 - extension.Length), extension);
        }
        return name;
    }
}

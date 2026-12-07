using System.Text;

namespace BagIt;

/// <summary>Unicode normalization helpers used to compare filenames reliably across filesystems.</summary>
public static class BagUnicode
{
    /// <summary>Returns the NFC normalized form of <paramref name="value"/>.</summary>
    public static string Normalize(string value) => value.Normalize(NormalizationForm.FormC);

    /// <summary>
    /// Maps each normalized name to its original value.
    /// </summary>
    /// <exception cref="FileNormalizationConflict">Two names normalize to the same value.</exception>
    public static IReadOnlyDictionary<string, string> BuildNormalizedLookup(IEnumerable<string> names)
    {
        var output = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            var normalized = Normalize(name);
            if (output.TryGetValue(normalized, out var existing))
            {
                throw new FileNormalizationConflict(name, existing);
            }
            output[normalized] = name;
        }
        return output;
    }
}

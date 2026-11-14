namespace FlyPatch.Lang;

/// <summary>An error in a FlyPatch script, at a known (or not yet known) source position.</summary>
public class FlyPatchException(string message, int line, int col) : Exception(message)
{
    /// <summary>1-based source line, or 0 if not yet known.</summary>
    public int Line = line;

    /// <summary>1-based source column, or 0 if not known.</summary>
    public int Col = col;

    /// <summary>Creates an error whose position will be filled in by the statement runner.</summary>
    public FlyPatchException(string message) : this(message, 0, 0)
    {
    }

    /// <summary>Formats this error for the user, including the offending source line if available.</summary>
    /// <param name="sourceLines">The script's lines.</param>
    /// <param name="label">Which script it is, for scripts other than the FlyPatch Script parameter (eg "'sharpen' (from the prompt)"), or null.</param>
    public string Format(string[] sourceLines, string label = null)
    {
        string name = label is null ? "FlyPatch" : $"FlyPatch {label}";
        if (Line <= 0)
        {
            return $"{name}: {Message}";
        }
        string where = Col > 0 ? $"line {Line}, col {Col}" : $"line {Line}";
        string result = $"{name} {where}: {Message}";
        if (sourceLines is not null && Line - 1 < sourceLines.Length)
        {
            result += $"\n    > {sourceLines[Line - 1].Trim()}";
        }
        return result;
    }
}

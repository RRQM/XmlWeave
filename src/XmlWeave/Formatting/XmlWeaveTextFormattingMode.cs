namespace XmlWeave;

/// <summary>Direction of an opt-in text presentation conversion.</summary>
public enum XmlWeaveTextFormattingMode
{
    /// <summary>Normalize selected values to LF and add presentation indentation and padding.</summary>
    Format,
    /// <summary>Remove a complete presentation wrapper and normalize selected values to LF.</summary>
    Restore
}

namespace XmlWeave;

/// <summary>Diagnostic category for explicit attribute contracts.</summary>
public enum XmlWeaveAttributeError
{
    /// <summary>A required, nonempty attribute was not provided.</summary>
    Missing,
    /// <summary>An attribute was not declared in the contract.</summary>
    Unknown,
    /// <summary>A declared attribute failed conversion or validation.</summary>
    Invalid
}

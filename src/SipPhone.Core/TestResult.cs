namespace SipPhone.Core;

public enum Outcome { Ok, Warning, Failed, Info }

/// <summary>Result of one diagnostic test (DNS, OPTIONS, registration, call).</summary>
public sealed record TestResult(
    DateTime Time,
    string Name,
    Outcome Outcome,
    string Summary,
    IReadOnlyList<string> Details,
    TimeSpan Duration);

/// <summary>A problem (or the absence of problems) the analyzer found.</summary>
public sealed record Finding(Outcome Severity, string Title, string Hint);

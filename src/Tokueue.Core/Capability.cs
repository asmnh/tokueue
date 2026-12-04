namespace Tokueue.Core;

public readonly record struct Capability
{
    private readonly string? tag;

    private Capability(string tag) => this.tag = tag;

    public static Capability Vision { get; } = new("vision");
    public static Capability ToolUse { get; } = new("tool_use");

    public string Value => tag ?? throw new InvalidOperationException("An uninitialized capability has no tag.");

    public static Capability Parse(string? value) =>
        TryParse(value, out var capability)
            ? capability
            : throw new FormatException("A capability tag must be nonempty and contain no commas, whitespace, or control characters.");

    public static bool TryParse(string? value, out Capability capability)
    {
        if (string.IsNullOrEmpty(value) ||
            value.Any(character => character == ',' || char.IsWhiteSpace(character) || char.IsControl(character)))
        {
            capability = default;
            return false;
        }

        capability = new Capability(value);
        return true;
    }

    public override string ToString() => Value;
}

using System.Globalization;
using LlamaApp.Llama;

namespace LlamaApp.LlamaCpp.Tests;

/// <summary>
/// Boundary-relative build numbers derived from the single <c>LLAMA_VERSION</c>
/// pin, so pinned-runtime test data follows every pin bump while expected
/// outcomes stay fixed literals. Deliberately independent of the production
/// version parser.
/// </summary>
internal static class RuntimePinFixture
{
    /// <summary>The build number of the <c>b&lt;number&gt;</c> pin tag, shifted
    /// by <paramref name="offset"/>: negative is below the pin, 0 is the pin
    /// itself, positive is newer.</summary>
    public static int Build(int offset)
    {
        var pin = LlamaVersion.LLAMA_VERSION;
        if (pin[0] != 'b') throw new InvalidOperationException($"Unexpected runtime pin tag: {pin}");
        return int.Parse(pin.AsSpan(1), CultureInfo.InvariantCulture) + offset;
    }
}

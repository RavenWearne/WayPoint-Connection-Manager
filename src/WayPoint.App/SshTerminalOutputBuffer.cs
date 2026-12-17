using System.Text;

namespace WayPoint.App;

/// <summary>Turns common SSH terminal control sequences into a bounded, readable text view.</summary>
internal sealed class SshTerminalOutputBuffer(int maxCharacters = 512_000)
{
    private enum ParserState { Text, Escape, Csi, Osc, OscEscape }

    private readonly TerminalOutputBuffer output = new(maxCharacters);
    private readonly StringBuilder csiParameters = new();
    private ParserState state;

    internal string Text => output.Text;

    internal void Replace(string? value)
    {
        output.Replace(value);
        csiParameters.Clear();
        state = ParserState.Text;
    }

    internal string Append(string? value)
    {
        if (string.IsNullOrEmpty(value)) return output.Text;
        var visible = new StringBuilder(value.Length);
        foreach (char character in value)
        {
            switch (state)
            {
                case ParserState.Text:
                    if (character == '\u001b') state = ParserState.Escape;
                    else if (character is '\r' or '\n' or '\t' || !char.IsControl(character)) visible.Append(character);
                    break;
                case ParserState.Escape:
                    if (character == '[')
                    {
                        csiParameters.Clear();
                        state = ParserState.Csi;
                    }
                    else if (character == ']') state = ParserState.Osc;
                    else
                    {
                        state = ParserState.Text;
                        if (character == 'c') ClearScreen(visible);
                    }
                    break;
                case ParserState.Csi:
                    if (character is >= '\u0040' and <= '\u007e')
                    {
                        if (character == 'J' && IsClearDisplay(csiParameters)) ClearScreen(visible);
                        csiParameters.Clear();
                        state = ParserState.Text;
                    }
                    else if (character is >= '\u0020' and <= '\u003f' && csiParameters.Length < 64)
                        csiParameters.Append(character);
                    else if (character == '\u001b')
                    {
                        csiParameters.Clear();
                        state = ParserState.Escape;
                    }
                    break;
                case ParserState.Osc:
                    if (character == '\u0007') state = ParserState.Text;
                    else if (character == '\u001b') state = ParserState.OscEscape;
                    break;
                case ParserState.OscEscape:
                    state = character == '\\' ? ParserState.Text : ParserState.Osc;
                    break;
            }
        }

        if (visible.Length > 0) output.Append(visible.ToString());
        return output.Text;
    }

    private void ClearScreen(StringBuilder pendingText)
    {
        if (pendingText.Length > 0)
        {
            output.Append(pendingText.ToString());
            pendingText.Clear();
        }
        output.Clear();
    }

    private static bool IsClearDisplay(StringBuilder parameters)
    {
        string value = parameters.ToString().TrimStart('?', '>', '!');
        return value.Split(';', StringSplitOptions.RemoveEmptyEntries).Any(parameter => parameter is "2" or "3");
    }
}

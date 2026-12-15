using System.Text;

namespace WebBlocker.Cli;

/// <summary>
/// Shows a challenge and reads it back one key at a time. Pasting is refused: a paste
/// arrives as a burst of keys already waiting, which hand typing never produces.
/// </summary>
internal static class ChallengePrompt
{
    public static string Group(string text)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            if (i > 0 && i % 40 == 0) sb.Append("\n  ");
            else if (i > 0 && i % 5 == 0) sb.Append(' ');
            sb.Append(text[i]);
        }
        return sb.ToString();
    }

    /// <summary>Returns what was typed, or null if the user pressed Esc.</summary>
    public static string? Read(string text)
    {
        if (Console.IsInputRedirected)
        {
            Console.Error.WriteLine("This needs an interactive terminal (the text has to be typed by hand).");
            return null;
        }

        Console.WriteLine();
        Console.WriteLine("  " + Group(text));
        Console.WriteLine();
        Console.WriteLine("Type it exactly (spaces don't matter; pasting is blocked). Enter to submit, Esc to give up.");

        var typed = new StringBuilder();
        Console.Write("> ");
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (Console.KeyAvailable)
            {
                while (Console.KeyAvailable) Console.ReadKey(intercept: true);
                typed.Clear();
                Console.WriteLine();
                Console.WriteLine("That looked like a paste, so it was cleared. Type it by hand.");
                Console.Write("> ");
                continue;
            }

            switch (key.Key)
            {
                case ConsoleKey.Enter:
                    Console.WriteLine();
                    return typed.ToString();
                case ConsoleKey.Escape:
                    Console.WriteLine();
                    return null;
                case ConsoleKey.Backspace:
                    if (typed.Length > 0)
                    {
                        typed.Length--;
                        Console.Write("\b \b");
                    }
                    break;
                default:
                    if (!char.IsControl(key.KeyChar))
                    {
                        typed.Append(key.KeyChar);
                        Console.Write(key.KeyChar);
                    }
                    break;
            }
        }
    }

    /// <summary>Keeps asking until the text matches or the user gives up.</summary>
    public static bool TypeUntilMatch(string text)
    {
        while (true)
        {
            var answer = Read(text);
            if (answer is null) return false;
            if (string.Concat(answer.Where(c => !char.IsWhiteSpace(c))) == text) return true;
            Console.WriteLine("That doesn't match. Try again.");
        }
    }

    /// <summary>Counts down in place. Returns false if the user pressed Esc.</summary>
    public static bool CountDown(TimeSpan wait, string what)
    {
        var end = DateTime.UtcNow + wait;
        while (DateTime.UtcNow < end)
        {
            var left = end - DateTime.UtcNow;
            Console.Write($"\r{what} in {(int)left.TotalMinutes}:{left.Seconds:00}  (Esc to cancel) ");
            if (!Console.IsInputRedirected && Console.KeyAvailable && Console.ReadKey(true).Key == ConsoleKey.Escape)
            {
                Console.WriteLine();
                return false;
            }
            Thread.Sleep(250);
        }
        Console.WriteLine();
        return true;
    }
}

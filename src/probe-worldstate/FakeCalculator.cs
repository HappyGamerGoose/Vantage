// SPDX-License-Identifier: MIT
// Vantage — probe-worldstate/FakeCalculator.cs
//
// A desktop with Calculator windows that fail the way the real ones did in a logged
// run: a window shows its display before it takes keys, and one more window covers
// the one in use a moment later. Time is counted, not waited for.

using System.Globalization;
using Vantage.Services.Agent;

internal sealed class FakeCalculator : ICalculatorDesk
{
    internal sealed class Window
    {
        public int Handle;
        public string Title = "Calculator";
        public long OpensAt;
        public long TakesKeysAt;
        public bool Readable = true;
        public string Mode = "Standard";
        public string Typed = "";
        public string Expression = "";
        public double Display;
        public int LosesFirstKeys;
        public readonly List<string> History = new();
    }

    public readonly List<Window> Windows = new();
    public readonly List<string> Pressed = new();
    public int TimesTyped;
    public Action<FakeCalculator>? AfterTyping;
    public long ElapsedMs { get; private set; }

    public static FakeCalculator With(params Window[] windows)
    {
        var desk = new FakeCalculator();
        for (var i = 0; i < windows.Length; i++) windows[i].Handle = i + 1;
        desk.Windows.AddRange(windows);
        return desk;
    }

    // The one that opened last is in front.
    private Window InFront => Windows.Where(window => window.OpensAt <= ElapsedMs).OrderBy(window => window.OpensAt).Last();
    public (IntPtr Window, string Title) Front => ((IntPtr)InFront.Handle, InFront.Title);

    public Task WaitAsync(int ms, CancellationToken ct) { ElapsedMs += ms; return Task.CompletedTask; }

    public Task<string> ReadAsync(IntPtr handle)
    {
        ElapsedMs += 15;
        var window = Windows.First(open => (IntPtr)open.Handle == handle);
        if (!window.Readable) return Task.FromResult("Rechner");
        if (window.Mode == "Date calculation") return Task.FromResult("Calculator Calculation mode Difference between dates From 20 July 1969 To 11 December 1972 Difference Difference 1240 days Date calculation mode");
        var history = window.History.Count == 0 ? "There’s no history yet." : string.Join(" ", Enumerable.Reverse(window.History));
        return Task.FromResult($"Calculator Expression is {window.Expression} Display is {Shown(window.Display)} {history} {window.Mode} Calculator mode");
    }

    public Task TypeAsync(string text, CancellationToken ct)
    {
        TimesTyped++;
        var window = InFront;
        if (window.TakesKeysAt <= ElapsedMs)
        {
            window.Typed += text[Math.Min(window.LosesFirstKeys, text.Length)..];
            window.LosesFirstKeys = 0;
            window.Expression = window.Typed;
            if (window.Typed.EndsWith('='))
            {
                window.Display = window.Mode == "Scientific" ? Arithmetic.Evaluate(window.Typed) ?? 0 : LeftToRight(window.Typed);
                window.History.Add($"{window.Typed} {Shown(window.Display)}");
                window.Typed = "";
            }
        }
        AfterTyping?.Invoke(this);
        return Task.CompletedTask;
    }

    public void Press(string combo)
    {
        Pressed.Add(combo);
        var window = InFront;
        if (window.TakesKeysAt > ElapsedMs) return;
        if (combo == "esc") { window.Typed = window.Expression = ""; window.Display = 0; }
        if (combo == "alt+2") { window.Mode = "Scientific"; window.Typed = window.Expression = ""; window.Display = 0; }
    }

    private static string Shown(double value) => value.ToString("#,0.#############", CultureInfo.CurrentCulture);

    // Standard mode has no brackets and works in the order the keys are pressed.
    private static double LeftToRight(string sum)
    {
        double total = 0;
        var number = "";
        var with = '+';
        foreach (var key in sum)
        {
            if (char.IsAsciiDigit(key) || key == '.') { number += key; continue; }
            if (key is '(' or ')') continue;
            if (number.Length > 0)
            {
                var value = double.Parse(number, CultureInfo.InvariantCulture);
                total = with switch { '+' => total + value, '-' => total - value, '*' => total * value, _ => total / value };
                number = "";
            }
            with = key;
        }
        return total;
    }
}

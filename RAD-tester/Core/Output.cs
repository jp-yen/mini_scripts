// Output.cs - 出力シンク (CLI コンソール / GUI RichTextBox 切替用)

using System;

namespace RadiusTest
{
    // ------------------------------------------------------------------
    // 出力シンク (CLI コンソール / GUI RichTextBox / イベント連携用)
    // ------------------------------------------------------------------
    public readonly record struct Seg(ConsoleColor C, string T);

    public interface IOutput
    {
        void Write(Seg[] line);
    }

    public class ConsoleOutput : IOutput
    {
        public void Write(Seg[] line)
        {
            foreach (Seg s in line)
            {
                Console.ForegroundColor = s.C;
                Console.Write(s.T);
            }
            Console.ResetColor();
            Console.WriteLine();
        }
    }

    public static class Out
    {
        public static IOutput Sink = new ConsoleOutput();
        public static Action<string>? Prompt;
        public static Func<string, string?>? PromptFunc;

        public static void Line(ConsoleColor c, string text)
        {
            Sink.Write(new[] { new Seg(c, text) });
        }

        public static void Blank()
        {
            Sink.Write(new[] { new Seg(ConsoleColor.Gray, "") });
        }

        public static void Segs(params Seg[] segs)
        {
            Sink.Write(segs);
        }
    }
}

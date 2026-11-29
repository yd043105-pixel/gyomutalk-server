using System;
using System.IO;
using System.Linq;
using System.Text;

// A stand-in for codex.exe: AiChecks starts itself as "Codex" with AI_CHECKS_FAKE_CODEX set to a state file.
// The state file holds the sign-in ("chatgpt", "apikey", "none" or "limit"); every call is written to <state>.log.
static class FakeCodex
{
    public static int Run(string[] args, string state)
    {
        var now = File.Exists(state) ? File.ReadAllText(state).Trim() : "none";
        // Codex reads its standard input as UTF-8, whatever the console code page is.
        var input = args.Contains("-") ? new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false)).ReadToEnd() : "";
        File.AppendAllText(state + ".log", string.Join(" ", args) + "\n<stdin>" + input + "</stdin>\n", Encoding.UTF8);
        switch (args.FirstOrDefault())
        {
            case "login" when args.Length > 1 && args[1] == "status":
                Console.WriteLine(now switch { "chatgpt" or "limit" => "Logged in using ChatGPT", "apikey" => "Logged in using an API key - sk-proj-***", _ => "Not logged in" });
                return now == "none" ? 1 : 0;
            case "logout": File.WriteAllText(state, "none"); Console.WriteLine("Successfully logged out"); return 0;
            case "login": File.WriteAllText(state, "chatgpt"); Console.WriteLine("Successfully logged in"); return 0;
            case "exec":
                if (now == "limit") { Console.Error.WriteLine("ERROR: You've hit your usage limit. Upgrade to Plus to continue using Codex (https://chatgpt.com/explore/plus), or try again at Dec 17th, 2026 8:29 AM."); return 0; }
                if (now != "chatgpt") { Console.Error.WriteLine("ERROR: Not logged in"); return 1; }
                var output = args[Array.IndexOf(args, "-o") + 1];
                File.WriteAllText(output, "다듬음: " + input[(input.LastIndexOf("---\n", StringComparison.Ordinal) + 4)..].Trim() + "\n", new UTF8Encoding(false));
                return 0;
            default: return 2;
        }
    }
}

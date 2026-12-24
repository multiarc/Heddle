using System;
using System.IO;

namespace Heddle.Tool
{
    /// <summary>
    /// The <c>heddle</c> CLI entry point. Usage:
    /// <code>heddle render &lt;template&gt; [--model-json &lt;file&gt;] [--out &lt;file&gt;] [--root &lt;dir&gt;]</code>
    /// Hosts the full dynamic engine (the T4-successor story): invoked from an MSBuild <c>Exec</c> step it turns data
    /// into generated source, and the resulting artifact carries no runtime Heddle dependency.
    /// </summary>
    public static class Program
    {
        public static int Main(string[] args)
        {
            // What a build writes must not depend on the machine's regional settings.
            System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
            Compile.ImageLoadContext.ProcessEndsWithTheInvocation = true;
            return Run(args, Console.Out, Console.Error);
        }

        /// <summary>Runs the CLI with injectable streams (testable). Returns a process exit code.</summary>
        public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
        {
            if (args == null || args.Length == 0 || IsHelp(args[0]))
            {
                stdout.WriteLine(Usage);
                return args != null && args.Length != 0 && IsHelp(args[0]) ? 0 : 1;
            }

            if (string.Equals(args[0], "compile", StringComparison.Ordinal))
                return RunCompile(args, stdout, stderr);

            if (!string.Equals(args[0], "render", StringComparison.Ordinal))
            {
                stderr.WriteLine("Unknown command '" + args[0] + "'.");
                stderr.WriteLine(Usage);
                return 2;
            }

            string template = null, modelJsonPath = null, outPath = null, root = null;
            for (int i = 1; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--model-json":
                    case "--out":
                    case "--root":
                        string option = args[i];
                        if (++i == args.Length || string.IsNullOrWhiteSpace(args[i]) ||
                            args[i].StartsWith("--", StringComparison.Ordinal))
                        {
                            stderr.WriteLine("Missing value for option '" + option + "'.");
                            return 2;
                        }

                        if (option == "--model-json")
                            modelJsonPath = args[i];
                        else if (option == "--out")
                            outPath = args[i];
                        else
                            root = args[i];
                        break;
                    default:
                        if (args[i].StartsWith("-", StringComparison.Ordinal))
                        {
                            stderr.WriteLine("Unknown option '" + args[i] + "'.");
                            return 2;
                        }

                        if (template != null)
                        {
                            stderr.WriteLine("Unexpected argument '" + args[i] + "'.");
                            return 2;
                        }

                        template = args[i];
                        break;
                }
            }

            if (string.IsNullOrWhiteSpace(template))
            {
                stderr.WriteLine("A template path is required.");
                stderr.WriteLine(Usage);
                return 2;
            }

            try
            {
                if (!File.Exists(template))
                {
                    stderr.WriteLine("Template file not found: " + template);
                    return 3;
                }

                var templateText = File.ReadAllText(template);
                var modelJson = modelJsonPath != null ? File.ReadAllText(modelJsonPath) : null;
                var effectiveRoot = root ?? Path.GetDirectoryName(Path.GetFullPath(template));

                var output = HeddleRenderer.Render(templateText, modelJson, effectiveRoot);

                if (outPath != null)
                    File.WriteAllText(outPath, output);
                else
                    stdout.Write(output);
                return 0;
            }
            catch (Exception ex)
            {
                stderr.WriteLine("heddle: " + ex.Message);
                return 4;
            }
        }

        private static int RunCompile(string[] args, TextWriter stdout, TextWriter stderr)
        {
            Compile.CompileRequest request;
            try
            {
                request = Compile.ResponseFile.Parse(args);
            }
            catch (Compile.ResponseFileException ex)
            {
                stderr.WriteLine("heddle: " + ex.Message);
                return 2;
            }

            try
            {
                return Compile.CompileCommand.Run(request, stdout, stderr);
            }
            catch (Exception ex)
            {
                // A host fault before any template compiled carries nothing template-specific.
                stderr.WriteLine("heddle: " + ex.Message);
                return 3;
            }
        }

        private static bool IsHelp(string arg) =>
            arg == "-h" || arg == "--help" || arg == "help" || arg == "-?";

        private const string Usage =
            "heddle — render a Heddle template against a JSON model (T4-successor codegen).\n\n" +
            "Usage:\n" +
            "  heddle render <template> [--model-json <file>] [--out <file>] [--root <dir>]\n" +
            "  heddle compile @<response-file>\n\n" +
            "Options:\n" +
            "  --model-json <file>  JSON file whose object is the template model (objects -> members,\n" +
            "                       arrays -> @list/@for, scalars -> primitives). Omit for a model-less template.\n" +
            "  --out <file>         Write output to this file instead of stdout.\n" +
            "  --root <dir>         Resolver root for @partial/@<< imports (default: the template's directory).";
    }
}

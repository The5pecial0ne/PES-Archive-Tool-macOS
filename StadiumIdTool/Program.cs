using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace StadiumIdTool
{
    // Gives a PES 2021 stadium a new stadium ID (st009 -> st041, say), on a Mac or anywhere else.
    //
    // A released stadium folder (the one holding "Asset" and "common") has its ID baked in all over
    // the place: folder names, archive names, paths inside the .fpk/.fpkd archives, the .fox2 scene
    // files, the .fmdl models and a few loose xml files. This tool works on a copy of that folder:
    //
    //   1. unpacks every archive with GzsTool,
    //   2. turns every .fox2 into xml with FoxTool, swaps the ID, and builds it back,
    //   3. swaps the ID in the text files and inside the .fmdl models,
    //   4. renames every file and folder that carries the old ID,
    //   5. repacks the archives and tidies up.
    //
    // The original folder is never touched.
    public static class Program
    {
        private static readonly Regex StadiumIdPattern = new Regex("^st[0-9]{3}$", RegexOptions.IgnoreCase);

        // Files we treat as plain text. Anything else is binary.
        private static readonly HashSet<string> TextExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".xml", ".json", ".ini", ".txt", ".lua", ".csv"
        };

        // Binary formats where the ID sits in a plain string table and a same-length swap is safe.
        private static readonly HashSet<string> SwappableBinaryExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".fmdl"
        };

        private static string gzsTool;
        private static string foxTool;

        public static int Main(string[] args)
        {
            try
            {
                return Run(args);
            }
            catch (ToolException error)
            {
                Console.Error.WriteLine("Error: " + error.Message);
                return 1;
            }
        }

        private static int Run(string[] args)
        {
            var positional = new List<string>();
            string oldId = null;
            string outputPath = null;
            bool keepWorkFiles = false;

            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--old":
                        oldId = NextArgument(args, ref i, "--old");
                        break;
                    case "--out":
                        outputPath = NextArgument(args, ref i, "--out");
                        break;
                    case "--keep-work-files":
                        keepWorkFiles = true;
                        break;
                    case "-h":
                    case "--help":
                        PrintUsage();
                        return 0;
                    default:
                        positional.Add(args[i]);
                        break;
                }
            }

            if (positional.Count != 2)
            {
                PrintUsage();
                return 1;
            }

            string source = Path.GetFullPath(positional[0].TrimEnd('/', '\\'));
            string newId = positional[1].ToLowerInvariant();

            if (!Directory.Exists(source))
                throw new ToolException("Can't find the folder " + source);
            if (!StadiumIdPattern.IsMatch(newId))
                throw new ToolException("A stadium ID looks like st041: \"st\" followed by three digits. Got \"" + positional[1] + "\".");

            oldId = oldId?.ToLowerInvariant() ?? DetectStadiumId(source);
            if (!StadiumIdPattern.IsMatch(oldId))
                throw new ToolException("The old ID \"" + oldId + "\" doesn't look like a stadium ID.");
            if (oldId == newId)
                throw new ToolException("The stadium already uses " + newId + ".");

            FindHelperTools();

            outputPath = Path.GetFullPath(outputPath ?? source + " " + newId);
            if (Directory.Exists(outputPath) || File.Exists(outputPath))
                throw new ToolException("Something called " + outputPath + " already exists. Move it away or pick another --out.");

            Console.WriteLine("Changing stadium {0} -> {1}", oldId, newId);
            Console.WriteLine("  from: " + source);
            Console.WriteLine("  into: " + outputPath);
            Console.WriteLine();

            var swap = new IdSwap(oldId, newId);

            Step("Copying the stadium");
            CopyDirectory(source, outputPath);

            Step("Unpacking archives");
            List<string> archiveXmls = UnpackArchives(outputPath);
            Console.WriteLine("    {0} archives", archiveXmls.Count);

            Step("Updating .fox2 scene files");
            int fox2Changed = UpdateFox2Files(outputPath, swap);
            Console.WriteLine("    {0} changed", fox2Changed);

            Step("Updating text and model files");
            var (textChanged, modelsChanged, untouched) = UpdateOtherFiles(outputPath, swap);
            Console.WriteLine("    {0} text files, {1} models", textChanged, modelsChanged);

            Step("Renaming files and folders");
            int renamed = RenamePaths(outputPath, swap);
            Console.WriteLine("    {0} renamed", renamed);

            Step("Repacking archives");
            // The archives' work files were renamed along with everything else; follow them.
            RepackArchives(archiveXmls
                .Select(xml => Path.Combine(outputPath, swap.InPath(Path.GetRelativePath(outputPath, xml))))
                .ToList(), keepWorkFiles);

            Step("Checking the result");
            List<string> leftovers = FindLeftovers(outputPath, oldId);

            Console.WriteLine();
            if (untouched.Count > 0)
            {
                Console.WriteLine("These files mention {0} but are in a format this tool doesn't edit, so they were left as they are:", oldId);
                foreach (string file in untouched)
                    Console.WriteLine("  " + Path.GetRelativePath(outputPath, file));
                Console.WriteLine();
            }

            if (leftovers.Count > 0)
            {
                Console.WriteLine("Still mentions {0} (worth a look):", oldId);
                foreach (string file in leftovers)
                    Console.WriteLine("  " + Path.GetRelativePath(outputPath, file));
                Console.WriteLine();
            }

            Console.WriteLine("Done. Your stadium with ID {0} is in:", newId);
            Console.WriteLine("  " + outputPath);
            Console.WriteLine("Remember to update its line in map_teams.txt / map_competitions.txt.");
            return 0;
        }

        private static void PrintUsage()
        {
            Console.WriteLine("StadiumIdTool - give a PES 2021 stadium a new stadium ID");
            Console.WriteLine();
            Console.WriteLine("Usage:");
            Console.WriteLine("  StadiumIdTool <stadium folder> <new id> [--old st009] [--out <folder>] [--keep-work-files]");
            Console.WriteLine();
            Console.WriteLine("  <stadium folder>   the released stadium, the folder that holds \"Asset\" and \"common\"");
            Console.WriteLine("  <new id>           for example st041");
            Console.WriteLine("  --old              the current ID, if it can't be worked out from Asset/model/bg");
            Console.WriteLine("  --out              where to write the result (default: \"<stadium folder> <new id>\")");
            Console.WriteLine("  --keep-work-files  leave the unpacked archive folders and xml files in place");
            Console.WriteLine();
            Console.WriteLine("The original folder is never changed; the result is written as a copy.");
        }

        private static string NextArgument(string[] args, ref int i, string name)
        {
            if (i + 1 >= args.Length)
                throw new ToolException(name + " needs a value.");
            return args[++i];
        }

        private static void Step(string text)
        {
            Console.WriteLine("==> " + text);
        }

        // The stadium's own folder is Asset/model/bg/stNNN. If there's exactly one, that's the ID.
        private static string DetectStadiumId(string root)
        {
            string bg = Path.Combine(root, "Asset", "model", "bg");
            if (!Directory.Exists(bg))
                throw new ToolException("No Asset/model/bg inside " + root + ". Pick the folder that holds \"Asset\" and \"common\".");

            var ids = Directory.GetDirectories(bg)
                .Select(Path.GetFileName)
                .Where(name => StadiumIdPattern.IsMatch(name))
                .Select(name => name.ToLowerInvariant())
                .Distinct()
                .ToList();

            if (ids.Count == 1)
                return ids[0];
            if (ids.Count == 0)
                throw new ToolException("Couldn't find a stNNN folder in Asset/model/bg. Give the current ID with --old.");
            throw new ToolException("Found more than one stadium ID (" + string.Join(", ", ids) + "). Say which one to change with --old.");
        }

        // GzsTool and FoxTool live next to this tool. Environment variables can point elsewhere.
        private static void FindHelperTools()
        {
            string here = AppContext.BaseDirectory;
            gzsTool = Environment.GetEnvironmentVariable("GZSTOOL") ?? FindExecutable(here, "GzsTool");
            foxTool = Environment.GetEnvironmentVariable("FOXTOOL") ?? FindExecutable(here, "FoxTool");
        }

        private static string FindExecutable(string folder, string name)
        {
            foreach (string candidate in new[] { name, name + ".exe", Path.Combine(name, name) })
            {
                string path = Path.Combine(folder, candidate);
                if (File.Exists(path))
                    return path;
            }
            throw new ToolException("Can't find " + name + " next to this tool in " + folder + ".");
        }

        private static void CopyDirectory(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (string dir in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
            foreach (string file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
            {
                if (Path.GetFileName(file) == ".DS_Store")
                    continue;
                File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)));
            }
        }

        // A folder called "foo_fpk" or "foo_fpkd" is an unpacked archive, ours or one left behind.
        private static bool IsInsideUnpackedArchive(string root, string path)
        {
            string relative = Path.GetRelativePath(root, Path.GetDirectoryName(path));
            return relative.Split(Path.DirectorySeparatorChar)
                .Any(part => part.EndsWith("_fpk", StringComparison.OrdinalIgnoreCase)
                          || part.EndsWith("_fpkd", StringComparison.OrdinalIgnoreCase));
        }

        private static List<string> UnpackArchives(string root)
        {
            var archives = Directory.GetFiles(root, "*", SearchOption.AllDirectories)
                .Where(f => f.EndsWith(".fpk", StringComparison.OrdinalIgnoreCase)
                         || f.EndsWith(".fpkd", StringComparison.OrdinalIgnoreCase))
                .Where(f => !IsInsideUnpackedArchive(root, f))
                .OrderBy(f => f, StringComparer.Ordinal)
                .ToList();

            var xmls = new List<string>();
            foreach (string archive in archives)
            {
                // Work files left over from an earlier edit would get mixed into the repack, so
                // start every archive from a clean unpack.
                string unpacked = UnpackedFolderOf(archive);
                string xml = archive + ".xml";
                if (Directory.Exists(unpacked))
                    Directory.Delete(unpacked, true);
                if (File.Exists(xml))
                    File.Delete(xml);

                RunTool(gzsTool, archive);
                if (!File.Exists(xml))
                    throw new ToolException("GzsTool couldn't unpack " + archive);
                xmls.Add(xml);
            }
            return xmls;
        }

        // stadium.fpkd -> stadium_fpkd
        private static string UnpackedFolderOf(string archive)
        {
            string extension = Path.GetExtension(archive).TrimStart('.');
            return Path.Combine(Path.GetDirectoryName(archive),
                Path.GetFileNameWithoutExtension(archive) + "_" + extension);
        }

        private static int UpdateFox2Files(string root, IdSwap swap)
        {
            int changed = 0;
            var fox2Files = Directory.GetFiles(root, "*.fox2", SearchOption.AllDirectories);
            foreach (string fox2 in fox2Files)
            {
                string xml = fox2 + ".xml";
                bool hadXmlAlready = File.Exists(xml);
                string scratchXml = hadXmlAlready ? fox2 + ".stadiumid.xml" : xml;

                if (hadXmlAlready)
                {
                    // Someone's own fox2.xml sits next to it. Leave theirs alone and decompile
                    // from a temporary copy instead, so nothing of theirs gets overwritten.
                    string scratchFox2 = fox2 + ".stadiumid.fox2";
                    File.Copy(fox2, scratchFox2);
                    RunTool(foxTool, scratchFox2);
                    File.Delete(scratchFox2);
                    scratchXml = scratchFox2 + ".xml";
                }
                else
                {
                    RunTool(foxTool, fox2);
                }

                if (!File.Exists(scratchXml))
                    throw new ToolException("FoxTool couldn't read " + fox2);

                string text = File.ReadAllText(scratchXml);
                string swapped = swap.InText(text);
                if (swapped != text)
                {
                    File.WriteAllText(scratchXml, swapped, new UTF8Encoding(false));
                    string rebuilt = scratchXml.Substring(0, scratchXml.Length - ".xml".Length);
                    File.Delete(rebuilt);
                    RunTool(foxTool, scratchXml);
                    if (!File.Exists(rebuilt))
                        throw new ToolException("FoxTool couldn't rebuild " + fox2);
                    if (rebuilt != fox2)
                    {
                        File.Delete(fox2);
                        File.Move(rebuilt, fox2);
                    }
                    changed++;
                }
                File.Delete(scratchXml);
            }
            return changed;
        }

        private static (int text, int models, List<string> untouched) UpdateOtherFiles(string root, IdSwap swap)
        {
            int text = 0, models = 0;
            var untouched = new List<string>();

            foreach (string file in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
            {
                string extension = Path.GetExtension(file);
                if (extension.Equals(".fox2", StringComparison.OrdinalIgnoreCase))
                    continue; // done already
                if (extension.Equals(".fpk", StringComparison.OrdinalIgnoreCase)
                    || extension.Equals(".fpkd", StringComparison.OrdinalIgnoreCase))
                    continue; // rebuilt from the unpacked files at the end

                if (TextExtensions.Contains(extension))
                {
                    string content = File.ReadAllText(file);
                    string swapped = swap.InText(content);
                    if (swapped != content)
                    {
                        File.WriteAllText(file, swapped, new UTF8Encoding(false));
                        text++;
                    }
                    continue;
                }

                byte[] bytes = File.ReadAllBytes(file);
                if (!swap.Occurs(bytes))
                    continue;

                if (SwappableBinaryExtensions.Contains(extension))
                {
                    swap.InBytes(bytes);
                    File.WriteAllBytes(file, bytes);
                    models++;
                }
                else
                {
                    untouched.Add(file);
                }
            }
            return (text, models, untouched);
        }

        // Renames the deepest entries first, so a folder is renamed only after everything in it.
        private static int RenamePaths(string root, IdSwap swap)
        {
            int renamed = 0;
            var entries = Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories)
                .OrderByDescending(p => p.Count(c => c == Path.DirectorySeparatorChar))
                .ThenBy(p => p, StringComparer.Ordinal)
                .ToList();

            foreach (string entry in entries)
            {
                string name = Path.GetFileName(entry);
                string newName = swap.InName(name);

                // Stadium Server add-ons keep per-stadium content in a folder named after the bare
                // number: AddOn/<addon>/009/...
                if (newName == name && IsAddOnStadiumFolder(root, entry, swap.OldNumber))
                    newName = swap.NewNumber;

                if (newName == name)
                    continue;

                string target = Path.Combine(Path.GetDirectoryName(entry), newName);
                if (Directory.Exists(target) || File.Exists(target))
                    throw new ToolException("Can't rename " + entry + " because " + target + " already exists.");

                if (Directory.Exists(entry))
                    Directory.Move(entry, target);
                else
                    File.Move(entry, target);
                renamed++;
            }
            return renamed;
        }

        private static bool IsAddOnStadiumFolder(string root, string entry, string number)
        {
            if (!Directory.Exists(entry) || Path.GetFileName(entry) != number)
                return false;
            string[] parts = Path.GetRelativePath(root, entry).Split(Path.DirectorySeparatorChar);
            return parts.Length == 3 && parts[0].Equals("AddOn", StringComparison.OrdinalIgnoreCase);
        }

        private static void RepackArchives(List<string> xmls, bool keepWorkFiles)
        {
            foreach (string xml in xmls)
            {
                string archive = xml.Substring(0, xml.Length - ".xml".Length);
                if (File.Exists(archive))
                    File.Delete(archive);

                RunTool(gzsTool, xml);
                if (!File.Exists(archive))
                    throw new ToolException("GzsTool couldn't repack " + xml);

                if (!keepWorkFiles)
                {
                    File.Delete(xml);
                    string unpacked = UnpackedFolderOf(archive);
                    if (Directory.Exists(unpacked))
                        Directory.Delete(unpacked, true);
                }
            }
        }

        // Anything that still says the old ID: in a name, or inside a file (archives included,
        // since GzsTool stores their paths as plain text).
        private static List<string> FindLeftovers(string root, string oldId)
        {
            var swap = new IdSwap(oldId, oldId);
            var leftovers = new List<string>();
            foreach (string file in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
            {
                bool inName = swap.Occurs(Encoding.ASCII.GetBytes(Path.GetRelativePath(root, file)));
                if (inName || swap.Occurs(File.ReadAllBytes(file)))
                    leftovers.Add(file);
            }
            return leftovers;
        }

        private static void RunTool(string tool, string argument)
        {
            var info = new ProcessStartInfo(tool)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(tool)
            };
            info.ArgumentList.Add(argument);

            using (Process process = Process.Start(info))
            {
                // Read both streams fully so a chatty tool can't fill a pipe and stall.
                var stderr = process.StandardError.ReadToEndAsync();
                string stdout = process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                if (process.ExitCode != 0)
                {
                    throw new ToolException(string.Format("{0} failed on {1}:\n{2}{3}",
                        Path.GetFileName(tool), argument, stdout, stderr.Result));
                }
            }
        }
    }

    // The ID swap itself. "st009" is only replaced where it stands as an ID: not straight after a
    // letter or digit ("best009") and not straight before a digit ("st0091").
    internal sealed class IdSwap
    {
        private readonly string oldId;
        private readonly string newId;
        private readonly Regex textPattern;
        private readonly byte[] oldBytes;
        private readonly byte[] newBytes;

        public IdSwap(string oldId, string newId)
        {
            this.oldId = oldId;
            this.newId = newId;
            textPattern = new Regex("(?<![A-Za-z0-9])" + Regex.Escape(oldId) + "(?![0-9])", RegexOptions.IgnoreCase);
            oldBytes = Encoding.ASCII.GetBytes(oldId);
            newBytes = Encoding.ASCII.GetBytes(newId);
        }

        public string OldNumber => oldId.Substring(2);
        public string NewNumber => newId.Substring(2);

        // Keeps the case of what it replaces: ST009 becomes ST041, st009 becomes st041.
        public string InText(string text)
        {
            return textPattern.Replace(text, match =>
                char.IsUpper(match.Value[0]) ? newId.ToUpperInvariant() : newId);
        }

        public string InName(string name) => InText(name);

        public string InPath(string path)
        {
            // Takes a path relative to the stadium folder and swaps it part by part, the same way
            // the renamer did. (The stadium folder's own name is never renamed.)
            string[] parts = path.Split(Path.DirectorySeparatorChar);
            return string.Join(Path.DirectorySeparatorChar.ToString(), parts.Select(InName));
        }

        public bool Occurs(byte[] bytes) => FindNext(bytes, 0) >= 0;

        // Same-length swap inside a binary file.
        public void InBytes(byte[] bytes)
        {
            int at = 0;
            while ((at = FindNext(bytes, at)) >= 0)
            {
                bool upper = bytes[at] == (byte)'S';
                for (int i = 0; i < newBytes.Length; i++)
                {
                    byte b = newBytes[i];
                    bytes[at + i] = upper && b >= (byte)'a' && b <= (byte)'z' ? (byte)(b - 32) : b;
                }
                at += newBytes.Length;
            }
        }

        private int FindNext(byte[] bytes, int start)
        {
            for (int i = start; i <= bytes.Length - oldBytes.Length; i++)
            {
                bool match = true;
                for (int j = 0; j < oldBytes.Length; j++)
                {
                    byte b = bytes[i + j];
                    byte o = oldBytes[j];
                    // Letters compare without case, digits exactly.
                    if (b != o && !(o >= (byte)'a' && o <= (byte)'z' && b == (byte)(o - 32)))
                    {
                        match = false;
                        break;
                    }
                }
                if (!match)
                    continue;
                if (i > 0 && IsLetterOrDigit(bytes[i - 1]))
                    continue;
                int after = i + oldBytes.Length;
                if (after < bytes.Length && bytes[after] >= (byte)'0' && bytes[after] <= (byte)'9')
                    continue;
                return i;
            }
            return -1;
        }

        private static bool IsLetterOrDigit(byte b)
        {
            return (b >= (byte)'0' && b <= (byte)'9')
                || (b >= (byte)'a' && b <= (byte)'z')
                || (b >= (byte)'A' && b <= (byte)'Z');
        }
    }

    internal sealed class ToolException : Exception
    {
        public ToolException(string message) : base(message) { }
    }
}

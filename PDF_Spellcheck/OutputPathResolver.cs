using System;
using System.IO;
using IOPath = System.IO.Path;

namespace PDF_Spellcheck
{
    /// <summary>
    /// Single authoritative output root for the entire run.
    /// No caller should ever Path.Combine(outputDir, ...) directly again.
    /// </summary>
    public static class OutputPathResolver
    {
        private static string? _root;

        public static string Root =>
            _root ?? throw new InvalidOperationException(
                "OutputPathResolver is not initialized. Call OutputPathResolver.Initialize(outputDir) before writing files.");

        public static void Initialize(string outputDir)
        {
            if (string.IsNullOrWhiteSpace(outputDir))
                throw new ArgumentException("outputDir is null/empty.", nameof(outputDir));

            // Normalize + create
            var full = IOPath.GetFullPath(outputDir);
            Directory.CreateDirectory(full);

            _root = full;
        }

        /// <summary>
        /// Resolve a file name into the initialized output folder.
        /// Guards against passing a full path by mistake.
        /// </summary>
        public static string Resolve(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
                throw new ArgumentException("fileName is null/empty.", nameof(fileName));

            // If someone passes a path, force them to pass only a file name.
            if (fileName.IndexOfAny(new[] { IOPath.DirectorySeparatorChar, IOPath.AltDirectorySeparatorChar }) >= 0)
                throw new ArgumentException($"Resolve() expects a file name only, not a path: '{fileName}'");

            return IOPath.Combine(Root, fileName);
        }

        /// <summary>
        /// Convenience: create subfolders under Root.
        /// </summary>
        public static string ResolveDir(string folderName)
        {
            if (string.IsNullOrWhiteSpace(folderName))
                throw new ArgumentException("folderName is null/empty.", nameof(folderName));

            if (folderName.IndexOfAny(new[] { IOPath.DirectorySeparatorChar, IOPath.AltDirectorySeparatorChar }) >= 0)
                throw new ArgumentException($"ResolveDir() expects a folder name only, not a path: '{folderName}'");

            var dir = IOPath.Combine(Root, folderName);
            Directory.CreateDirectory(dir);
            return dir;
        }
    }
}
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using WinFindGrep.Models;

namespace WinFindGrep.Services
{
    public class FileSearchService
    {
        public event Action<string> OnStatusUpdate;
        public event Action<int> OnProgressUpdate;
        public event Action<string> OnErrorOccurred;

        public async Task<List<SearchResult>> SearchFilesAsync(
            string[] directories,
            string[] filters,
            bool searchInSubFolders,
            string searchText,
            bool matchCase,
            bool matchWholeWord,
            bool useRegex,
            bool useExtendedSearch,
            Action<string, int, int> progressCallback,
            CancellationToken cancellationToken = default)
        {
            var allFiles = await GetFilesToSearchAsync(directories, filters, searchInSubFolders, cancellationToken);
            var matches = new List<SearchResult>();
            
            OnStatusUpdate?.Invoke("Searching files...");
            OnProgressUpdate?.Invoke(0); // Initial progress

            // Give back the UI thread immediately; the rest will execute on a thread-pool thread.
            await Task.Yield();

            if (allFiles == null || !allFiles.Any())
            {
                OnStatusUpdate?.Invoke("No files found to search.");
                OnProgressUpdate?.Invoke(100); // No files, so 100% complete
                return matches;
            }

            var filesToSearch = allFiles.Distinct().ToList();
            int totalFiles = filesToSearch.Count;
            int filesProcessed = 0;

            foreach (var file in filesToSearch)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Invoke the progressCallback with current file details once per file
                progressCallback?.Invoke(Path.GetFileName(file), filesProcessed + 1, totalFiles);

                try
                {
                    var fileResults = SearchInFile(file, searchText, matchCase, matchWholeWord, useRegex, useExtendedSearch);
                    if (fileResults.Any())
                    {
                        matches.AddRange(fileResults);
                    }
                }
                catch (Exception ex)
                {
                    OnErrorOccurred?.Invoke($"Error searching file {file}: {ex.Message}");
                }

                filesProcessed++;
                int currentProgress = (int)((double)filesProcessed / totalFiles * 100);
                OnProgressUpdate?.Invoke(currentProgress);
            }

            OnStatusUpdate?.Invoke($"Search complete. Found {matches.Count} matches in {filesProcessed} files.");
            OnProgressUpdate?.Invoke(100);
            return matches;
        }

        internal async Task<List<string>> GetFilesToSearchAsync(string[] directories, string[] filters, bool searchInSubFolders, CancellationToken cancellationToken)
        {
            var allFiles = new List<string>();
            if (filters.Length == 0)
            {
                filters = new[] { "*.*" };
            }

            foreach (var directory in directories)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!Directory.Exists(directory))
                {
                    continue;
                }

                try
                {
                    foreach (var filter in filters)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        // Use EnumerateFiles and ToList to execute immediately but with less overhead than GetFiles
                        var filesInCurrentDir = await Task.Run(() => Directory.EnumerateFiles(directory, filter, SearchOption.TopDirectoryOnly).ToList(), cancellationToken);
                        allFiles.AddRange(filesInCurrentDir);
                    }

                    if (searchInSubFolders)
                    {
                        var subDirectories = await Task.Run(() => Directory.GetDirectories(directory), cancellationToken);
                        foreach (var subDir in subDirectories)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            allFiles.AddRange(await GetFilesRecursivelyAsync(subDir, filters, cancellationToken));
                        }
                    }
                }
                catch (UnauthorizedAccessException)
                {
                    // Skip top-level directory if we can't access it
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    // Handle other potential exceptions
                }
            }

            return allFiles.Distinct().ToList();
        }

        private async Task<List<string>> GetFilesRecursivelyAsync(string directory, string[] filters, CancellationToken cancellationToken)
        {
            var files = new List<string>();

            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                foreach (var filter in filters)
                {
                    // Use EnumerateFiles and ToList
                    var filesInCurrentDir = await Task.Run(() => Directory.EnumerateFiles(directory, filter, SearchOption.TopDirectoryOnly).ToList(), cancellationToken);
                    files.AddRange(filesInCurrentDir);
                }

                var subDirectories = await Task.Run(() => Directory.GetDirectories(directory), cancellationToken);
                foreach (var subDir in subDirectories)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    files.AddRange(await GetFilesRecursivelyAsync(subDir, filters, cancellationToken));
                }
            }
            catch (UnauthorizedAccessException)
            {
                // This is expected for system folders, so we just skip them and continue.
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // Log or handle other unexpected errors if necessary, but continue.
            }

            return files;
        }

        internal List<SearchResult> SearchInFile(
            string filePath, 
            string searchText, 
            bool matchCase, 
            bool matchWholeWord, 
            bool useRegex, 
            bool useExtendedSearch)
        {
            var results = new List<SearchResult>();

            try
            {
                // Prepare helpers once per file
                string searchTextProcessed = useExtendedSearch ? ProcessExtendedSearch(searchText) : searchText;

                Regex? regex = null;
                if (useRegex)
                {
                    try
                    {
                        var regexOptions = matchCase ? RegexOptions.None : RegexOptions.IgnoreCase;
                        regex = new Regex(searchText, regexOptions | RegexOptions.Compiled);
                    }
                    catch
                    {
                        // Invalid regex – fall back to normal search
                        useRegex = false;
                    }
                }

                void SearchLines(Encoding encoding)
                {
                    using var reader = new StreamReader(filePath, encoding, detectEncodingFromByteOrderMarks: false);
                    string? line;
                    int lineNumber = 0;

                    while ((line = reader.ReadLine()) != null)
                    {
                        lineNumber++;
                        bool found;

                        if (useRegex)
                        {
                            found = regex!.IsMatch(line);
                        }
                        else
                        {
                            found = PerformNormalSearch(line, searchTextProcessed, matchCase, matchWholeWord);
                        }

                        if (found)
                        {
                            results.Add(new SearchResult
                            {
                                FilePath = filePath,
                                LineNumber = lineNumber,
                                LineContent = line,
                                LastModified = File.GetLastWriteTime(ResolveTarget(filePath))
                            });
                        }
                    }
                }

                // Same choice of encoding as in ReadTextWithEncoding, so Find and Replace see the same text
                var marked = DetectMarkedEncoding(filePath);
                try
                {
                    SearchLines(marked ?? StrictUtf8);
                }
                catch (DecoderFallbackException)
                {
                    results.Clear();
                    // A marked file with damaged characters is still shown; Replace refuses to change it
                    SearchLines(marked == null ? SingleByte : Encoding.GetEncoding(marked.CodePage));
                }
            }
            catch (Exception)
            {
                // File might be binary or inaccessible, skip it
            }

            return results;
        }

        internal bool PerformNormalSearch(string line, string searchText, bool matchCase, bool matchWholeWord)
        {
            var comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            if (matchWholeWord)
            {
                var options = matchCase ? RegexOptions.None : RegexOptions.IgnoreCase;
                return Regex.IsMatch(line, BuildWholeWordPattern(searchText), options);
            }

            return line.IndexOf(searchText, comparison) >= 0;
        }

        internal string ProcessExtendedSearch(string searchText)
        {
            return searchText
                .Replace("\\n", "\n")
                .Replace("\\r", "\r")
                .Replace("\\t", "\t")
                .Replace("\\0", "\0");
        }
        
        // Negative lookarounds ensure the search text is not preceded or followed by a word
        // character (\w), making it a "whole word". This is more robust than \b in some edge
        // cases involving punctuation.
        private static string BuildWholeWordPattern(string searchText) =>
            $@"(?<!\w){Regex.Escape(searchText)}(?!\w)";

        /// <summary>
        /// Replaces every occurrence of the search text in the files of the given matches, using
        /// the same rules as the search, and returns the number of replacements made.
        /// </summary>
        public async Task<int> ReplaceInFilesAsync(
            string searchText, 
            string replaceText, 
            List<SearchResult> matchesToReplace, 
            bool matchCase, 
            bool matchWholeWord, 
            bool useRegex, 
            bool useExtendedSearch,
            Action<string, int, int> progressCallback,
            CancellationToken cancellationToken = default)
        {
            int replacedCount = 0;
            
            // Group by file path to process each file once
            // (a link and the file it points to are the same file)
            var fileGroups = matchesToReplace
                .GroupBy(m => ResolveTarget(m.FilePath),
                    OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
                .ToList();
            
            progressCallback?.Invoke("Preparing replacement...", 0, fileGroups.Count);
            
            if (string.IsNullOrEmpty(searchText))
            {
                return 0;
            }

            var replaceInLine = CreateLineReplacer(
                searchText, replaceText, matchCase, matchWholeWord, useRegex, useExtendedSearch);

            await Task.Run(() =>
            {
                for (int i = 0; i < fileGroups.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var filePath = fileGroups[i].Key;
                    progressCallback?.Invoke(Path.GetFileName(filePath), i + 1, fileGroups.Count);
                    
                    try
                    {
                        if (fileGroups[i].Any(m => m.LastModified != File.GetLastWriteTime(filePath)))
                        {
                            throw new IOException("the file has changed since the search.");
                        }

                        var (content, encoding) = ReadTextWithEncoding(filePath);
                        if (ReferenceEquals(encoding, SingleByte) && replaceText.Any(ch => ch > 127))
                        {
                            throw new IOException(
                                "the file has an unknown older encoding, so only plain English characters can be inserted.");
                        }

                        int fileCount = 0;

                        // Work line by line, as the search does, so that patterns such as ^ and $
                        // mean the same in both. The line endings themselves stay untouched.
                        var newContent = ReplaceLines(content, line =>
                        {
                            var (text, count) = replaceInLine(line);
                            fileCount += count;
                            return text;
                        });

                        // Files without a replacement are never rewritten
                        if (fileCount > 0)
                        {
                            // Encode everything first: if that fails, the file is still untouched
                            var newBytes = encoding.GetPreamble().Concat(encoding.GetBytes(newContent)).ToArray();
                            WriteSafely(filePath, newBytes);
                            replacedCount += fileCount;
                        }
                    }
                    catch (Exception ex)
                    {
                        OnErrorOccurred?.Invoke($"{filePath}: {ex.Message}");
                    }
                }
            }, cancellationToken);
            
            return replacedCount;
        }

        // Refuses bytes that aren't UTF-8 instead of turning them into replacement characters
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

        // For files in an older single-byte encoding. Latin-1 keeps every byte as it is, and refuses
        // a replacement text it can't store instead of writing question marks.
        private static readonly Encoding SingleByte = Encoding.GetEncoding(
            "iso-8859-1", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

        /// <summary>
        /// Applies a function to every line, empty ones included, with the same idea of a line as
        /// <see cref="TextReader.ReadLine"/>, and keeps the line endings.
        /// </summary>
        private static string ReplaceLines(string content, Func<string, string> replaceLine)
        {
            var result = new StringBuilder(content.Length);
            int start = 0;
            while (start < content.Length)
            {
                int length = content.AsSpan(start).IndexOfAny('\r', '\n');
                int end = length < 0 ? content.Length : start + length;
                result.Append(replaceLine(content.Substring(start, end - start)));

                start = end;
                if (start < content.Length)
                {
                    bool isCrLf = content[start] == '\r' && start + 1 < content.Length && content[start + 1] == '\n';
                    int terminatorLength = isCrLf ? 2 : 1;
                    result.Append(content, start, terminatorLength);
                    start += terminatorLength;
                }
            }

            return result.ToString();
        }

        /// <summary>Returns a function that replaces within one line and counts the replacements.</summary>
        private Func<string, (string Text, int Count)> CreateLineReplacer(
            string searchText,
            string replaceText,
            bool matchCase,
            bool matchWholeWord,
            bool useRegex,
            bool useExtendedSearch)
        {
            var options = matchCase ? RegexOptions.None : RegexOptions.IgnoreCase;

            if (useRegex)
            {
                var regex = new Regex(searchText, options); // an invalid pattern is reported to the user
                return line =>
                {
                    int count = 0;
                    var text = regex.Replace(line, match =>
                    {
                        count++;
                        return match.Result(replaceText);
                    });
                    return (text, count);
                };
            }

            string textToFind = useExtendedSearch ? ProcessExtendedSearch(searchText) : searchText;
            string replacement = useExtendedSearch ? ProcessExtendedSearch(replaceText) : replaceText;

            if (matchWholeWord)
            {
                var regex = new Regex(BuildWholeWordPattern(textToFind), options);
                return line =>
                {
                    int count = 0;
                    // The evaluator inserts the replacement literally, so "$1" has no special meaning
                    var text = regex.Replace(line, _ =>
                    {
                        count++;
                        return replacement;
                    });
                    return (text, count);
                };
            }

            var comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            return line =>
            {
                int count = 0;
                for (int at = line.IndexOf(textToFind, comparison);
                     at >= 0;
                     at = line.IndexOf(textToFind, at + textToFind.Length, comparison))
                {
                    count++;
                }

                return (count == 0 ? line : line.Replace(textToFind, replacement, comparison), count);
            };
        }

        // Encodings that announce themselves with a byte order mark. UTF-32 comes before UTF-16
        // because its little-endian mark starts with the UTF-16 one.
        private static readonly Encoding[] MarkedEncodings =
        {
            new UTF8Encoding(true, true),
            new UTF32Encoding(false, true, true),
            new UTF32Encoding(true, true, true),
            new UnicodeEncoding(false, true, true),
            new UnicodeEncoding(true, true, true)
        };

        /// <summary>Returns the full path of the file itself, also when the path is a link to it.</summary>
        private static string ResolveTarget(string filePath)
        {
            try
            {
                return File.ResolveLinkTarget(filePath, returnFinalTarget: true)?.FullName ?? Path.GetFullPath(filePath);
            }
            catch (IOException)
            {
                return Path.GetFullPath(filePath); // reading the file will report what is wrong
            }
        }

        private static Encoding? DetectMarkedEncoding(string filePath)
        {
            var start = new byte[4];
            int length;
            using (var stream = File.OpenRead(filePath))
            {
                length = stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false);
            }

            return MarkedEncodings.FirstOrDefault(e => start.AsSpan(0, length).StartsWith(e.GetPreamble()));
        }

        /// <summary>
        /// Writes a complete copy next to the file and then swaps it in, so that a full disk or a
        /// crash can't leave a half-written file behind.
        /// </summary>
        private static void WriteSafely(string filePath, byte[] bytes)
        {
            if (new FileInfo(filePath).IsReadOnly)
            {
                throw new UnauthorizedAccessException("the file is read-only.");
            }

            var temporary = $"{filePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew))
                {
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }

                File.Replace(temporary, filePath, destinationBackupFileName: null);
            }
            finally
            {
                File.Delete(temporary); // does nothing after a successful swap
            }
        }

        /// <summary>
        /// Reads a file together with an encoding that writes the untouched parts back byte for byte.
        /// </summary>
        private static (string Content, Encoding Encoding) ReadTextWithEncoding(string filePath)
        {
            var bytes = File.ReadAllBytes(filePath);

            var marked = DetectMarkedEncoding(filePath);
            if (marked != null)
            {
                int markLength = marked.GetPreamble().Length;
                return (marked.GetString(bytes, markLength, bytes.Length - markLength), marked);
            }

            // Text without a byte order mark has no zero bytes. Pictures, programs, archives and
            // unmarked UTF-16 do, and changing the length of anything in them would break them.
            if (Array.IndexOf(bytes, (byte)0) >= 0)
            {
                throw new IOException("this looks like a binary file.");
            }

            try
            {
                return (StrictUtf8.GetString(bytes), StrictUtf8);
            }
            catch (DecoderFallbackException)
            {
                return (SingleByte.GetString(bytes), SingleByte);
            }
        }
    }
}

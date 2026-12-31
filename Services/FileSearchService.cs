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

                using var reader = new StreamReader(filePath, Encoding.UTF8);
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
                            LastModified = File.GetLastWriteTime(filePath)
                        });
                    }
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
                return Regex.IsMatch(line, GetWholeWordPattern(searchText), matchCase ? RegexOptions.None : RegexOptions.IgnoreCase);
            }

            return line.IndexOf(searchText, comparison) >= 0;
        }

        // Shared by search and replace, so that both agree on what a whole word is.
        private static string GetWholeWordPattern(string searchText)
        {
            // This pattern uses negative lookarounds to ensure the search text is not preceded or
            // followed by a word character (\w), making it a "whole word". This is more robust
            // than \b in some edge cases involving punctuation.
            return $@"(?<!\w){Regex.Escape(searchText)}(?!\w)";
        }

        private static int CountOccurrences(string content, string text, StringComparison comparison)
        {
            if (text.Length == 0) return 0;

            int count = 0;
            int index = 0;
            while ((index = content.IndexOf(text, index, comparison)) >= 0)
            {
                count++;
                index += text.Length;
            }

            return count;
        }

        internal string ProcessExtendedSearch(string searchText)
        {
            return searchText
                .Replace("\\n", "\n")
                .Replace("\\r", "\r")
                .Replace("\\t", "\t")
                .Replace("\\0", "\0");
        }
        
        // Returns the number of occurrences replaced, not the number of files changed.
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
            var fileGroups = matchesToReplace.GroupBy(m => m.FilePath).ToList();
            
            progressCallback?.Invoke("Preparing replacement...", 0, fileGroups.Count);
            
            await Task.Run(() =>
            {
                for (int i = 0; i < fileGroups.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var filePath = fileGroups[i].Key;
                    progressCallback?.Invoke(Path.GetFileName(filePath), i + 1, fileGroups.Count);
                    
                    try
                    {
                        string content = File.ReadAllText(filePath);
                        int occurrences = 0;
                        
                        if (useRegex)
                        {
                            try
                            {
                                var regexOptions = matchCase ? RegexOptions.None : RegexOptions.IgnoreCase;
                                var regex = new Regex(searchText, regexOptions);
                                occurrences = regex.Matches(content).Count;
                                content = regex.Replace(content, replaceText);
                            }
                            catch
                            {
                                // Invalid regex, skip this file
                            }
                        }
                        else
                        {
                            string textToFind = useExtendedSearch ? ProcessExtendedSearch(searchText) : searchText;
                            string textToReplace = useExtendedSearch ? ProcessExtendedSearch(replaceText) : replaceText;
                            
                            var comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                            
                            if (matchWholeWord)
                            {
                                var regex = new Regex(GetWholeWordPattern(textToFind), matchCase ? RegexOptions.None : RegexOptions.IgnoreCase);
                                occurrences = regex.Matches(content).Count;
                                // The evaluator inserts the text as is; a plain string would treat "$1" or "$&" as a substitution.
                                content = regex.Replace(content, _ => textToReplace);
                            }
                            else
                            {
                                occurrences = CountOccurrences(content, textToFind, comparison);
                                content = content.Replace(textToFind, textToReplace, comparison);
                            }
                        }

                        if (occurrences > 0)
                        {
                            File.WriteAllText(filePath, content);
                            replacedCount += occurrences;
                        }
                    }
                    catch (Exception)
                    {
                        // Skip if file can't be read or written
                    }
                }
            }, cancellationToken);
            
            return replacedCount;
        }
    }
}

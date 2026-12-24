using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using Heddle.Data;
using Heddle.Runtime;
using Xunit;

namespace Heddle.Tests
{
    /// <summary>Test support for file-watcher fixtures: temp directories, reflection access to private members, and polling.</summary>
    internal static class FileWatcherTestSupport
    {
        public static string NewTempDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), "heddle-fw-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        /// <summary>Per-test stem unique across concurrent and parallel test hosts; prevents cross-process watcher collision.</summary>
        public static string NewStem() => "home-" + Guid.NewGuid().ToString("N").Substring(0, 8);

        public static void CleanupDir(string dir)
        {
            try
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, true);
            }
            catch (IOException)
            {
                // best-effort: a watcher handle may briefly outlive the test on slow teardown
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        public static TemplateOptions WatchOptions(string dir, string stem)
        {
            return new TemplateOptions(stem)
            {
                RootPath = dir,
                FileNamePostfix = ".heddle",
                EnableFileChangeCheck = true,
            };
        }

        public static FileSystemWatcher GetWatcher(HeddleTemplate template)
        {
            var field = typeof(HeddleTemplate).GetField("_watcher", BindingFlags.NonPublic | BindingFlags.Instance);
            return (FileSystemWatcher)field.GetValue(template);
        }

        /// <summary>Disables the watcher to prevent race between reflection-invoked and OS-delivered events.</summary>
        public static void Disarm(HeddleTemplate template)
        {
            var watcher = GetWatcher(template);
            if (watcher != null)
                watcher.EnableRaisingEvents = false;
        }

        private static void Invoke(HeddleTemplate template, string handler, params object[] args)
        {
            var method = typeof(HeddleTemplate).GetMethod(handler, BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(method);
            method.Invoke(template, args);
        }

        public static void InvokeChanged(HeddleTemplate template, string dir, string fileName, FileSystemWatcher sender = null)
            => Invoke(template, "FileChanged", sender ?? GetWatcher(template), new FileSystemEventArgs(WatcherChangeTypes.Changed, dir, fileName));

        public static void InvokeCreated(HeddleTemplate template, string dir, string fileName)
            => Invoke(template, "FileCreated", GetWatcher(template), new FileSystemEventArgs(WatcherChangeTypes.Created, dir, fileName));

        public static void InvokeDeleted(HeddleTemplate template, string dir, string fileName)
            => Invoke(template, "FileDeleted", GetWatcher(template), new FileSystemEventArgs(WatcherChangeTypes.Deleted, dir, fileName));

        public static void InvokeRenamed(HeddleTemplate template, string dir, string newName, string oldName)
            => Invoke(template, "FileRenamed", GetWatcher(template), new RenamedEventArgs(WatcherChangeTypes.Renamed, dir, newName, oldName));

        public static System.Collections.Concurrent.ConcurrentQueue<RuntimeDocument> GetSupersededQueue(HeddleTemplate template)
        {
            var field = typeof(HeddleTemplate).GetField("_supersededDocs", BindingFlags.NonPublic | BindingFlags.Instance);
            return (System.Collections.Concurrent.ConcurrentQueue<RuntimeDocument>)field.GetValue(template);
        }

        public static RuntimeDocument GetRuntimeDocument(HeddleTemplate template)
        {
            return template.CurrentDocument;
        }

        /// <summary>Retries file operations that collide with the engine's reload read.</summary>
        public static void RetryIO(Action operation, int timeoutMs = 5000)
        {
            var sw = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    operation();
                    return;
                }
                catch (IOException) when (sw.ElapsedMilliseconds < timeoutMs)
                {
                    Thread.Sleep(25);
                }
            }
        }

        /// <summary>Polls until <paramref name="condition"/> or timeout; FSW-timed tests assert the result.</summary>
        public static bool WaitFor(Func<bool> condition, int timeoutMs = 10000)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (condition())
                    return true;
                Thread.Sleep(25);
            }
            return condition();
        }
    }

    /// <summary>Tests watcher filter initialization and arming rules.</summary>
    public class FileWatcherFilterAndArmingTests
    {
        // Per-test watched-file stem: isolates this test from concurrent tests and parallel TFM hosts.
        private readonly string _stem = FileWatcherTestSupport.NewStem();

        [Theory]
        [InlineData("file")]
        [InlineData("watched")]
        [InlineData("inline")]
        [InlineData("recompile")]
        public void RetryAfterFailedWatchedCompileRetiresTheOldBinding(string mode)
        {
            var dir = FileWatcherTestSupport.NewTempDir();
            try
            {
                var old = FileWatcherTestSupport.WatchOptions(dir, _stem);
                old.OutputProfile = OutputProfile.Text;
                File.WriteAllText(old.FullPath, "@(Missing)");
                using var template = new HeddleTemplate(old, typeof(string));
                Assert.False(template.CompileResult.Success);
                var original = FileWatcherTestSupport.GetWatcher(template);
                Assert.True(original.EnableRaisingEvents);
                var next = FileWatcherTestSupport.WatchOptions(dir, _stem + "-next");
                next.EnableFileChangeCheck = mode == "watched";
                File.WriteAllText(next.FullPath, "@(this)");
                var context = new CompileContext(next, typeof(string));
                var result = mode switch
                {
                    "inline" => template.Compile("@(this)", typeof(string)),
                    "recompile" => template.Recompile("@(this)", context),
                    _ => template.Compile(context)
                };
                Assert.True(result.Success, result.ToString());
                Assert.Equal("&lt;", template.Generate("<"));
                var events = 0;
                template.OnFileChanged += (_, _) => events++;
                FileWatcherTestSupport.InvokeChanged(template, dir, original.Filter, original);
                Assert.Equal("&lt;", template.Generate("<"));
                Assert.Same(result, template.CompileResult);
                Assert.Equal(0, events);
                Assert.False(original.EnableRaisingEvents);
                if (next.EnableFileChangeCheck)
                {
                    var current = FileWatcherTestSupport.GetWatcher(template);
                    Assert.True(current.EnableRaisingEvents);
                    FileWatcherTestSupport.Disarm(template);
                    File.WriteAllText(next.FullPath, "next@(this)");
                    FileWatcherTestSupport.InvokeChanged(template, dir, current.Filter, current);
                    Assert.Equal("next&lt;", template.Generate("<"));
                }
                else
                    Assert.Null(FileWatcherTestSupport.GetWatcher(template));
            }
            finally
            {
                FileWatcherTestSupport.CleanupDir(dir);
            }
        }


        [Fact]
        public void WatchedReloadPreservesAmbientProfileAndCurrentModel()
        {
            var dir = FileWatcherTestSupport.NewTempDir();
            try
            {
                var options = FileWatcherTestSupport.WatchOptions(dir, _stem);
                options.OutputProfile = OutputProfile.Text;
                File.WriteAllText(options.FullPath, "@(this)");
                using var template = new HeddleTemplate(new CompileContext(options, typeof(object))
                {
                    ScopeType = typeof(string), OutputProfile = OutputProfile.Html
                });
                FileWatcherTestSupport.Disarm(template);
                Assert.Equal("&lt;", template.Generate("<"));
                string other = Directory.CreateDirectory(Path.Combine(dir, "other")).FullName;
                File.WriteAllText(Path.Combine(other, _stem + ".heddle"), "wrong file");
                template.Context.Options.RootPath = other;
                FileWatcherTestSupport.InvokeChanged(template, dir, _stem + ".heddle");
                Assert.True(template.CompileResult.Success, template.CompileResult.ToString());
                Assert.Equal("&lt;", template.Generate("<"));
                Assert.Throws<Heddle.Exceptions.TemplateProcessingException>(() => template.Generate(1));
            }
            finally
            {
                FileWatcherTestSupport.CleanupDir(dir);
            }
        }

        /// <summary>Watches <c>home.heddle</c> (not postfix-less) and is armed when flag on.</summary>
        [Fact]
        public void FilterEqualsTemplateNamePlusPostfix()
        {
            var dir = FileWatcherTestSupport.NewTempDir();
            try
            {
                File.WriteAllText(Path.Combine(dir, _stem + ".heddle"), "HELLO");
                using var template = new HeddleTemplate(FileWatcherTestSupport.WatchOptions(dir, _stem));
                Assert.True(template.CompileResult.Success, template.CompileResult.ToString());

                var watcher = FileWatcherTestSupport.GetWatcher(template);
                Assert.NotNull(watcher);
                Assert.Equal(_stem + ".heddle", watcher.Filter);
                Assert.True(watcher.EnableRaisingEvents, "the watcher must be armed (EnableRaisingEvents)");
            }
            finally
            {
                FileWatcherTestSupport.CleanupDir(dir);
            }
        }

        /// <summary>An inline-string compile never constructs a watcher.</summary>
        [Fact]
        public void InlineCompileInstallsNoWatcher()
        {
            using var template = new HeddleTemplate("inline", new CompileContext());
            Assert.True(template.CompileResult.Success, template.CompileResult.ToString());
            Assert.Null(FileWatcherTestSupport.GetWatcher(template));
        }

        /// <summary>A file compile with <c>EnableFileChangeCheck = false</c> never constructs a watcher.</summary>
        [Fact]
        public void FlagOffFileCompileInstallsNoWatcher()
        {
            var dir = FileWatcherTestSupport.NewTempDir();
            try
            {
                File.WriteAllText(Path.Combine(dir, _stem + ".heddle"), "HELLO");
                var options = FileWatcherTestSupport.WatchOptions(dir, _stem);
                options.EnableFileChangeCheck = false;
                using var template = new HeddleTemplate(options);
                Assert.True(template.CompileResult.Success, template.CompileResult.ToString());
                Assert.Null(FileWatcherTestSupport.GetWatcher(template));
            }
            finally
            {
                FileWatcherTestSupport.CleanupDir(dir);
            }
        }
    }
}

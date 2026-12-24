using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Heddle.Attributes;
using Heddle.Core;
using Heddle.Data;
using Heddle.Language;
using Heddle.Runtime;
using Xunit;

namespace Heddle.Tests
{
    /// <summary>
    /// The live-document swap under concurrent renders/publishers: coherent old-or-new output, no
    /// use-after-release, exactly-once release of every superseded document, post-Teardown publishes
    /// discarded not resurrected. Modeled on <see cref="BranchConcurrencyTests"/>; the correctness
    /// argument carries the guarantee, the green runs corroborate it.
    /// </summary>
    public class FileWatcherSwapConcurrencyTests
    {
        private readonly string _stem = FileWatcherTestSupport.NewStem();

        private static void AssertQueueDrained(HeddleTemplate template)
        {
            var queue = FileWatcherTestSupport.GetSupersededQueue(template);
            Assert.True(queue == null || queue.IsEmpty,
                "the superseded queue still holds " + (queue?.Count ?? 0) + " document(s) after quiescing");
        }

        [Fact]
        public void FailedWatcherStartupDoesNotPublishOrCacheTheDocument()
        {
            DisposalWitnessExtension.Register();
            var dir = FileWatcherTestSupport.NewTempDir();
            try
            {
                string folder = Directory.CreateDirectory(Path.Combine(dir, "current")).FullName;
                string moved = Path.Combine(dir, "moved");
                string name = _stem + ".heddle";
                string path = Path.Combine(folder, name);
                File.WriteAllText(path, "old@p1witness()");
                var resolver = new TemplateResolver(path, checkFileChange: true);
                DisposalWitnessExtension.Reset();
                DisposalWitnessExtension.OnCompletion = () => Directory.Move(folder, moved);
                using var failed = resolver.GetTemplate(name, "", out _);
                DisposalWitnessExtension.OnCompletion = null;
                Assert.True(Directory.Exists(moved));
                Assert.False(failed.CompileResult.Success);
                Assert.False(failed.Compiled);
                Assert.Null(FileWatcherTestSupport.GetWatcher(failed));
                Assert.Equal(DisposalWitnessExtension.CreatedCount, DisposalWitnessExtension.DisposedCount);
                Directory.Move(moved, folder);
                File.WriteAllText(path, "new");
                using var fresh = resolver.GetTemplate(name, "", out _);
                Assert.NotSame(failed, fresh);
                Assert.True(fresh.CompileResult.Success, fresh.CompileResult.ToString());
                Assert.Equal("new", fresh.Generate(null));
                Assert.True(FileWatcherTestSupport.GetWatcher(fresh).EnableRaisingEvents);
                var retry = failed.Compile(new CompileContext(FileWatcherTestSupport.WatchOptions(folder, _stem)));
                Assert.True(retry.Success, retry.ToString());
                Assert.Equal("new", failed.Generate(null));
            }
            finally
            {
                DisposalWitnessExtension.Reset();
                FileWatcherTestSupport.CleanupDir(dir);
            }
        }


        [Fact]
        public void RetryDuringRecoveryRetiresTheInFlightReload()
        {
            DisposalWitnessExtension.Register();
            var dir = FileWatcherTestSupport.NewTempDir();
            try
            {
                var options = FileWatcherTestSupport.WatchOptions(dir, _stem);
                File.WriteAllText(options.FullPath, "@(Missing)");
                using var template = new HeddleTemplate(options, typeof(string));
                Assert.False(template.CompileResult.Success);
                FileWatcherTestSupport.Disarm(template);
                File.WriteAllText(options.FullPath, "old@p1witness()");
                DisposalWitnessExtension.Reset();
                DisposalWitnessExtension.OnCompletion = () => template.Compile("new@(this)", typeof(string));
                FileWatcherTestSupport.InvokeChanged(template, dir, _stem + ".heddle");
                Assert.True(template.CompileResult.Success, template.CompileResult.ToString());
                Assert.Equal("new&lt;", template.Generate("<"));
                Assert.Null(FileWatcherTestSupport.GetWatcher(template));
                Assert.True(DisposalWitnessExtension.CreatedCount > 0);
                Assert.Equal(DisposalWitnessExtension.CreatedCount, DisposalWitnessExtension.DisposedCount);
                Assert.Equal(0, DisposalWitnessExtension.DoubleDisposeCount);
            }
            finally
            {
                DisposalWitnessExtension.Reset();
                FileWatcherTestSupport.CleanupDir(dir);
            }
        }


        [Fact]
        public void DisposeDuringFirstCompileCannotArmAWatcher()
        {
            DisposalWitnessExtension.Register();
            var dir = FileWatcherTestSupport.NewTempDir();
            using var template = new HeddleTemplate();
            try
            {
                var options = FileWatcherTestSupport.WatchOptions(dir, _stem);
                File.WriteAllText(options.FullPath, "@p1witness()");
                DisposalWitnessExtension.Reset();
                DisposalWitnessExtension.OnCompletion = template.Dispose;
                var result = template.Compile(new CompileContext(options));
                Assert.True(result.Success, result.ToString());
                Assert.False(template.Compiled);
                Assert.Null(FileWatcherTestSupport.GetWatcher(template));
                Assert.Equal(DisposalWitnessExtension.CreatedCount, DisposalWitnessExtension.DisposedCount);
            }
            finally
            {
                DisposalWitnessExtension.Reset();
                FileWatcherTestSupport.GetWatcher(template)?.Dispose();
                FileWatcherTestSupport.CleanupDir(dir);
            }
        }


        [Fact]
        public void ReloadKeepsModelAndEncoderWithTheirDocument()
        {
            var url = System.Text.Encodings.Web.UrlEncoder.Default;
            CompileContext Binding(bool alternate) => new CompileContext(
                new TemplateOptions { Encoder = alternate ? url : null },
                alternate ? typeof(string) : typeof(object));
            using var template = new HeddleTemplate("A@(this)", Binding(false));
            Assert.True(template.CompileResult.Success, template.CompileResult.ToString());

            Parallel.For(0, 10000, i =>
            {
                if (i % 101 == 0)
                {
                    bool alternate = i % 2 == 0;
                    var result = template.Recompile(alternate ? "B@(this)" : "A@(this)", Binding(alternate));
                    Assert.True(result.Success, result.ToString());
                }
                else
                {
                    var text = template.Generate("<");
                    Assert.True(text == "A&lt;" || text == "B%3C", text);
                }
            });
            AssertQueueDrained(template);
        }

        [Fact]
        public void OldDisposalFailureCannotReleaseThePublishedDocument()
        {
            HeddleTemplate.Configure(typeof(FileWatcherSwapConcurrencyTests).Assembly);
            DisposalWitnessExtension.Register();
            DisposalWitnessExtension.Reset();
            using var template = new HeddleTemplate("@profile(){{html@p1witness()}}@p1witness()@p1witness()");
            Assert.True(template.CompileResult.Success, template.CompileResult.ToString());
            DisposalWitnessExtension.ThrowOnDispose = true;
            try
            {
                var result = template.Recompile("@%<next>{{new}}%@\n@next()");
                Assert.True(result.Success, result.ToString());
                Assert.Equal("new", template.Generate(null).Trim());
                Assert.Equal(3, DisposalWitnessExtension.CreatedCount);
                Assert.Equal(3, DisposalWitnessExtension.DisposedCount);
                Assert.Equal(0, DisposalWitnessExtension.DoubleDisposeCount);
            }
            finally
            {
                DisposalWitnessExtension.ThrowOnDispose = false;
            }
        }

        [Fact]
        public void ConcurrentPublishersReceiveTheirOwnCompileResults()
        {
            using var template = new HeddleTemplate("initial");
            Parallel.For(0, 300, i =>
            {
                bool valid = i % 2 == 0;
                var result = template.Recompile(valid ? "valid" : "@(Missing)", new CompileContext(typeof(string)));
                Assert.Equal(valid, result.Success);
            });
            Assert.Equal("valid", template.Generate("data"));
        }

        /// <summary>The headline stress (test-with): 20k iterations of mostly renders with interleaved
        /// <c>Recompile</c> swaps between two distinguishable contents — every render is exactly OLD or NEW
        /// (never torn/empty), nothing throws <c>ObjectDisposedException</c> (no use-after-release), and the
        /// superseded queue is fully drained once renders quiesce.</summary>
        [Fact]
        public void RecompileSwapInterleavedWithConcurrentRendersIsCoherentAndLeakFree()
        {
            using var template = new HeddleTemplate("OLD", new CompileContext());
            Assert.True(template.CompileResult.Success, template.CompileResult.ToString());

            Parallel.For(0, 20000, i =>
            {
                if (i % 97 == 0)
                {
                    var result = template.Recompile(i % 2 == 0 ? "OLD" : "NEW", new CompileContext());
                    Assert.True(result.Success, result.ToString());
                }
                else
                {
                    var output = template.Generate(null);
                    Assert.True(output == "OLD" || output == "NEW", "torn render output: '" + output + "'");
                }
            });

            var final = template.Generate(null);
            Assert.True(final == "OLD" || final == "NEW", "torn final output: '" + final + "'");
            AssertQueueDrained(template);
        }

        /// <summary>The multi-publisher race the pre-<c>_publishGate</c> design failed (test-with):
        /// several tasks loop <c>Recompile</c> concurrently while renders run. Every output is coherent, no
        /// disposed-document render, and after quiescing + dispose every witness-carrying document was
        /// disposed exactly once (no double-release, no orphan).</summary>
        [Fact]
        public async Task ConcurrentPublishersDoNotTearOrDoubleReleaseUnderRenders()
        {
            HeddleTemplate.Configure(typeof(FileWatcherSwapConcurrencyTests).GetTypeInfo().Assembly);
            DisposalWitnessExtension.Register();
            DisposalWitnessExtension.Reset();

            var template = new HeddleTemplate("OLD@p1witness()", new CompileContext());
            Assert.True(template.CompileResult.Success, template.CompileResult.ToString());

            var tasks = new Task[6];
            for (var p = 0; p < 2; p++)
            {
                var seed = p;
                tasks[p] = Task.Run(() =>
                {
                    for (var i = 0; i < 150; i++)
                    {
                        var content = (i + seed) % 2 == 0 ? "OLD@p1witness()" : "NEW@p1witness()";
                        var result = template.Recompile(content, new CompileContext());
                        Assert.True(result.Success, result.ToString());
                    }
                });
            }
            for (var r = 2; r < 6; r++)
            {
                tasks[r] = Task.Run(() =>
                {
                    for (var i = 0; i < 3000; i++)
                    {
                        var output = template.Generate(null);
                        Assert.True(output == "OLD" || output == "NEW", "torn render output: '" + output + "'");
                    }
                });
            }
            await Task.WhenAll(tasks);

            var final = template.Generate(null);
            Assert.True(final == "OLD" || final == "NEW", "torn final output: '" + final + "'");
            AssertQueueDrained(template);

            template.Dispose();
            Assert.Equal(0, DisposalWitnessExtension.DoubleDisposeCount);
            Assert.Equal(DisposalWitnessExtension.CreatedCount, DisposalWitnessExtension.DisposedCount);
        }

        /// <summary>Drain-TOCTOU witness (deterministic interleaving via an in-render publisher):
        /// while a render of doc₁ is in flight, its extension publishes doc₂ (superseding doc₁, whose drain
        /// must defer on <c>_runners</c>) and then a NEW render on another thread snapshots and renders doc₂
        /// to completion. Neither render throws, both outputs match their snapshotted document, and the
        /// deferred doc₁ is released once the first render exits.</summary>
        [Fact]
        public void DrainDoesNotDisposeADocumentANewRenderHolds()
        {
            HeddleTemplate.Configure(typeof(FileWatcherSwapConcurrencyTests).GetTypeInfo().Assembly);
            ReentrantPublishExtension.Register();

            var template = new HeddleTemplate("OLD-@p1reentrant()", new CompileContext());
            Assert.True(template.CompileResult.Success, template.CompileResult.ToString());
            try
            {
                string innerRenderOutput = null;
                ReentrantPublishExtension.OnRender = () =>
                {
                    var result = template.Recompile("NEW", new CompileContext());
                    Assert.True(result.Success, result.ToString());
                    // Fresh render on another thread snapshots NEW while OLD render is in-flight.
                    innerRenderOutput = Task.Run(() => template.Generate(null)).GetAwaiter().GetResult();
                };

                var outerOutput = template.Generate(null);

                Assert.Equal("OLD-", outerOutput);
                Assert.Equal("NEW", innerRenderOutput);
                Assert.Equal("NEW", template.Generate(null));
                AssertQueueDrained(template);
            }
            finally
            {
                ReentrantPublishExtension.OnRender = null;
                template.Dispose();
            }
        }

        /// <summary>Ordering regression (deterministic): a reload triggered from INSIDE a render of
        /// the superseded document leaves the in-flight render's snapshot alive — the snapshot is taken after
        /// <c>EnterRender</c>'s increment, so the drain's <c>_runners</c> gate provably covers it.</summary>
        [Fact]
        public void SnapshotTakenAfterEnterRender()
        {
            HeddleTemplate.Configure(typeof(FileWatcherSwapConcurrencyTests).GetTypeInfo().Assembly);
            ReentrantPublishExtension.Register();

            var template = new HeddleTemplate("A@p1reentrant()B", new CompileContext());
            Assert.True(template.CompileResult.Success, template.CompileResult.ToString());
            try
            {
                ReentrantPublishExtension.OnRender = () =>
                {
                    var result = template.Recompile("SWAPPED", new CompileContext());
                    Assert.True(result.Success, result.ToString());
                };

                Assert.Equal("AB", template.Generate(null));
                Assert.Equal("SWAPPED", template.Generate(null));
                AssertQueueDrained(template);
            }
            finally
            {
                ReentrantPublishExtension.OnRender = null;
                template.Dispose();
            }
        }

        /// <summary>Dispose during a reload to exercise the publish guard. A callback
        /// queued on the retired watcher must also be ignored after teardown.</summary>
        [Fact]
        public void PublishAfterTeardownDisposesNewArtifactAndDoesNotResurrect()
        {
            HeddleTemplate.Configure(typeof(FileWatcherSwapConcurrencyTests).GetTypeInfo().Assembly);
            DisposalWitnessExtension.Register();
            var dir = FileWatcherTestSupport.NewTempDir();
            try
            {
                var path = Path.Combine(dir, _stem + ".heddle");
                File.WriteAllText(path, "LIVE@p1witness()");
                var template = new HeddleTemplate(FileWatcherTestSupport.WatchOptions(dir, _stem));
                Assert.True(template.CompileResult.Success, template.CompileResult.ToString());
                FileWatcherTestSupport.Disarm(template);
                var liveDoc = FileWatcherTestSupport.GetRuntimeDocument(template);
                Assert.NotNull(liveDoc);

                var watcher = FileWatcherTestSupport.GetWatcher(template);
                DisposalWitnessExtension.Reset();
                DisposalWitnessExtension.OnCompletion = template.Dispose;
                File.WriteAllText(path, "ZOMBIE@p1witness()");
                FileWatcherTestSupport.InvokeChanged(template, dir, _stem + ".heddle");

                Assert.True(DisposalWitnessExtension.CreatedCount > 0);
                // The old document and the newly compiled one both release their witnesses.
                Assert.Equal(DisposalWitnessExtension.CreatedCount + 1, DisposalWitnessExtension.DisposedCount);
                Assert.Equal(0, DisposalWitnessExtension.DoubleDisposeCount);
                var count = DisposalWitnessExtension.CreatedCount;
                FileWatcherTestSupport.InvokeChanged(template, dir, _stem + ".heddle", watcher);
                Assert.Equal(count, DisposalWitnessExtension.CreatedCount);
                Assert.Same(liveDoc, FileWatcherTestSupport.GetRuntimeDocument(template));
                AssertQueueDrained(template);
            }
            finally
            {
                DisposalWitnessExtension.Reset();
                FileWatcherTestSupport.CleanupDir(dir);
            }
        }

        /// <summary>The leak fix (deterministic): one idle reload (no concurrent render) disposes the
        /// superseded document at the publish drain — it is never orphaned.</summary>
        [Fact]
        public void SupersededDocumentIsDisposedAfterReloadWhenIdle()
        {
            HeddleTemplate.Configure(typeof(FileWatcherSwapConcurrencyTests).GetTypeInfo().Assembly);
            DisposalWitnessExtension.Register();
            var dir = FileWatcherTestSupport.NewTempDir();
            try
            {
                var path = Path.Combine(dir, _stem + ".heddle");
                File.WriteAllText(path, "ONE@p1witness()");
                using var template = new HeddleTemplate(FileWatcherTestSupport.WatchOptions(dir, _stem));
                Assert.True(template.CompileResult.Success, template.CompileResult.ToString());
                FileWatcherTestSupport.Disarm(template);
                DisposalWitnessExtension.Reset();

                File.WriteAllText(path, "TWO@p1witness()");
                FileWatcherTestSupport.InvokeChanged(template, dir, _stem + ".heddle");
                Assert.True(template.CompileResult.Success, template.CompileResult.ToString());

                Assert.Equal("TWO", template.Generate(null));
                Assert.Equal(1, DisposalWitnessExtension.DisposedCount);
                AssertQueueDrained(template);
                Assert.Equal(0, DisposalWitnessExtension.DoubleDisposeCount);
            }
            finally
            {
                FileWatcherTestSupport.CleanupDir(dir);
            }
        }
    }

    /// <summary>
    /// Disposal witness: one instance per compiled document occurrence; counts constructions and
    /// <c>Dispose(true)</c> calls (finalizer passes are ignored so background GC cannot skew the counts),
    /// flagging any instance disposed twice. The exactly-once-release assertions read these counters.
    /// </summary>
    [ExtensionName("p1witness")]
    public class DisposalWitnessExtension : AbstractExtension
    {
        private static readonly object Gate = new object();
        private static bool _registered;
        private static int _created;
        private static int _disposed;
        private static int _doubleDisposed;
        private int _myDisposeCount;
        internal static Action OnCompletion;
        internal static bool ThrowOnDispose { get; set; }

        public static int CreatedCount => Volatile.Read(ref _created);
        public static int DisposedCount => Volatile.Read(ref _disposed);
        public static int DoubleDisposeCount => Volatile.Read(ref _doubleDisposed);

        public DisposalWitnessExtension()
        {
            Interlocked.Increment(ref _created);
        }

        public static void Reset()
        {
            OnCompletion = null;
            Volatile.Write(ref _created, 0);
            Volatile.Write(ref _disposed, 0);
            Volatile.Write(ref _doubleDisposed, 0);
        }

        public static void Register()
        {
            lock (Gate)
            {
                if (_registered)
                    return;
                if (!TemplateFactory.Exists("p1witness"))
                    TemplateFactory.AddExtensions(new[]
                        { new ExtensionType("p1witness", typeof(DisposalWitnessExtension), false) });
                _registered = true;
            }
        }

        public override ExType InitStart(InitContext initContext, ExType dataType, ExType chainedType, ExType parent)
        {
            base.InitStart(initContext, dataType, chainedType, parent);
            if (OnCompletion != null)
                initContext.CompileScope.CompileContext.AddDelayedCompileTemplate(
                    initContext.CompileScope, initContext.ParseContext, this);
            return typeof(string);
        }

        public override void CompleteInit(CompileScope newScope, ParseContext parseContext) => OnCompletion?.Invoke();

        public override object ProcessData(in Scope scope) => string.Empty;

        public override void RenderData(in Scope scope)
        {
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (Interlocked.Exchange(ref _myDisposeCount, 1) == 0)
                    Interlocked.Increment(ref _disposed);
                else
                    Interlocked.Increment(ref _doubleDisposed);
            }
            base.Dispose(disposing);
            if (disposing && ThrowOnDispose)
                throw new InvalidOperationException("Failed disposal witness.");
        }
    }

    /// <summary>
    /// Reentrancy hook: on render it runs the test-supplied callback once (e.g. a
    /// <c>Recompile</c> that supersedes the very document this render was invoked from) — the deterministic
    /// driver for the snapshot-after-<c>EnterRender</c> and drain-gate regressions.
    /// </summary>
    [ExtensionName("p1reentrant")]
    public class ReentrantPublishExtension : AbstractExtension
    {
        private static readonly object Gate = new object();
        private static bool _registered;

        /// <summary>Set by a test; invoked (and cleared) on the next render of this extension.</summary>
        public static Action OnRender;
        internal static bool FailInitialization;
        internal static bool FailCompletion;

        public static void Register()
        {
            lock (Gate)
            {
                if (_registered)
                    return;
                if (!TemplateFactory.Exists("p1reentrant"))
                    TemplateFactory.AddExtensions(new[]
                        { new ExtensionType("p1reentrant", typeof(ReentrantPublishExtension), false) });
                _registered = true;
            }
        }

        public override ExType InitStart(InitContext initContext, ExType dataType, ExType chainedType, ExType parent)
        {
            base.InitStart(initContext, dataType, chainedType, parent);
            if (FailInitialization)
                throw new InvalidOperationException("initialization failure");
            if (FailCompletion)
                initContext.CompileScope.CompileContext.AddDelayedCompileTemplate(
                    initContext.CompileScope, initContext.ParseContext, this);
            return typeof(string);
        }

        public override void CompleteInit(CompileScope newScope, ParseContext parseContext)
        {
            if (FailCompletion)
                throw new InvalidOperationException("completion failure");
        }

        public override object ProcessData(in Scope scope)
        {
            RunCallback();
            return string.Empty;
        }

        public override void RenderData(in Scope scope)
        {
            RunCallback();
        }

        private static void RunCallback()
        {
            var callback = Interlocked.Exchange(ref OnRender, null);
            callback?.Invoke();
        }
    }
}

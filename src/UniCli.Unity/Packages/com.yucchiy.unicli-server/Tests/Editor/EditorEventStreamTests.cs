using System;
using System.Linq;
using NUnit.Framework;
using UniCli.Server.Editor;
using UniCli.Server.Editor.Handlers;

namespace UniCli.Server.Editor.Tests
{
    /// <summary>
    /// The event stream replaces polling Editor.Status in a loop, which is lossy: a compile that
    /// started and finished between two polls is indistinguishable from nothing happening. These
    /// cover the properties that make catching-up trustworthy — ordering, the cursor contract, and
    /// telling a caller when it fell too far behind instead of handing it a silent gap.
    /// </summary>
    [TestFixture]
    public class EditorEventStreamTests
    {
        [SetUp]
        public void Reset() => EditorEventStream.ResetForTesting();

        [TearDown]
        public void Clean() => EditorEventStream.ResetForTesting();

        [Test]
        public void Publish_AssignsIncreasingSequenceNumbers()
        {
            EditorEventStream.Publish("compile.started", "one");
            EditorEventStream.Publish("compile.finished", "two");

            var events = EditorEventStream.Since(0, null, 0, out var cursor, out _);

            Assert.That(events.Select(e => e.message), Is.EqualTo(new[] { "one", "two" }));
            Assert.That(events[0].seq, Is.LessThan(events[1].seq));
            Assert.That(cursor, Is.EqualTo(events[1].seq));
        }

        [Test]
        public void Since_ReturnsOnlyWhatIsNew()
        {
            EditorEventStream.Publish("a.one", "first");
            var afterFirst = EditorEventStream.CurrentSequence;
            EditorEventStream.Publish("a.two", "second");

            var events = EditorEventStream.Since(afterFirst, null, 0, out _, out _);

            Assert.That(events.Length, Is.EqualTo(1));
            Assert.That(events[0].message, Is.EqualTo("second"));
        }

        [Test]
        public void Cursor_RoundTripsToNothingNew()
        {
            EditorEventStream.Publish("a.one", "x");
            EditorEventStream.Since(0, null, 0, out var cursor, out _);

            Assert.That(EditorEventStream.Since(cursor, null, 0, out _, out _), Is.Empty,
                "polling again with the returned cursor must not repeat what was already seen");
        }

        [Test]
        public void Limit_StopsAtTheLastEventReturned()
        {
            for (var i = 0; i < 5; i++)
                EditorEventStream.Publish("a.kind", "e" + i);

            var first = EditorEventStream.Since(0, null, 2, out var cursor, out _);
            var second = EditorEventStream.Since(cursor, null, 2, out _, out _);

            Assert.That(first.Select(e => e.message), Is.EqualTo(new[] { "e0", "e1" }));
            Assert.That(second.Select(e => e.message), Is.EqualTo(new[] { "e2", "e3" }),
                "a limited read must resume exactly where it stopped, with nothing skipped");
        }

        [Test]
        public void OverflowingTheBuffer_ReportsWhatWasDropped()
        {
            // A caller that fell behind is told so; a silent gap would let it conclude the editor
            // had been idle.
            for (var i = 0; i < EditorEventStream.Capacity + 10; i++)
                EditorEventStream.Publish("a.kind", "e" + i);

            EditorEventStream.Since(1, null, 0, out _, out var dropped);

            Assert.That(dropped, Is.GreaterThan(0));
        }

        [Test]
        public void NothingDropped_WhenTheCallerKeptUp()
        {
            EditorEventStream.Publish("a.one", "x");
            EditorEventStream.Since(0, null, 0, out var cursor, out _);
            EditorEventStream.Publish("a.two", "y");

            EditorEventStream.Since(cursor, null, 0, out _, out var dropped);

            Assert.That(dropped, Is.Zero);
        }

        [Test]
        public void BufferIsBounded()
        {
            for (var i = 0; i < EditorEventStream.Capacity * 2; i++)
                EditorEventStream.Publish("a.kind", "e" + i);

            Assert.That(EditorEventStream.Since(0, null, 0, out _, out _).Length,
                Is.LessThanOrEqualTo(EditorEventStream.Capacity));
        }

        [TestCase("compile", "compile.started", true)]
        [TestCase("compile", "compile.finished", true)]
        [TestCase("compile", "domain.reloading", false)]
        [TestCase("compile.started", "compile.started", true)]
        [TestCase("compile.started", "compile.finished", false)]
        [TestCase("domain", "domain.reloaded", true)]
        public void KindFilter_MatchesOnDottedPrefix(string filter, string kind, bool expected)
        {
            Assert.That(EditorEventStream.MatchesKind(kind, new[] { filter }), Is.EqualTo(expected));
        }

        [Test]
        public void NoFilter_MatchesEverything()
        {
            Assert.That(EditorEventStream.MatchesKind("anything.at.all", null), Is.True);
            Assert.That(EditorEventStream.MatchesKind("anything.at.all", new string[0]), Is.True);
        }

        [Test]
        public void Filtering_DoesNotDisturbTheCursor()
        {
            EditorEventStream.Publish("compile.started", "c");
            EditorEventStream.Publish("log.error", "boom");

            var events = EditorEventStream.Since(0, new[] { "compile" }, 0, out var cursor, out _);

            Assert.That(events.Length, Is.EqualTo(1));
            Assert.That(cursor, Is.EqualTo(EditorEventStream.CurrentSequence),
                "a filtered read still advances past the events it chose not to return, " +
                "otherwise the next call replays them");
        }

        [Test]
        public void Published_RaisesForSubscribers()
        {
            EditorEvent seen = null;
            void Handler(EditorEvent e) => seen = e;

            EditorEventStream.Published += Handler;
            try
            {
                EditorEventStream.Publish("playmode.changed", "entered");
            }
            finally
            {
                EditorEventStream.Published -= Handler;
            }

            Assert.That(seen, Is.Not.Null, "the push transport depends on this");
            Assert.That(seen.kind, Is.EqualTo("playmode.changed"));
        }

        [Test]
        public void ASubscriberThatThrows_DoesNotBreakPublishing()
        {
            void Bad(EditorEvent _) => throw new System.InvalidOperationException("boom");

            EditorEventStream.Published += Bad;
            try
            {
                Assert.DoesNotThrow(() => EditorEventStream.Publish("a.kind", "still recorded"));
            }
            finally
            {
                EditorEventStream.Published -= Bad;
            }

            Assert.That(EditorEventStream.Since(0, null, 0, out _, out _).Length, Is.EqualTo(1));
        }

        [Test]
        public void EmptyKind_IsIgnored()
        {
            EditorEventStream.Publish("", "nowhere");
            EditorEventStream.Publish(null, "nowhere either");

            Assert.That(EditorEventStream.Since(0, null, 0, out _, out _), Is.Empty);
        }

        [Test]
        public void EventsCarryATimestamp()
        {
            EditorEventStream.Publish("a.kind", "x");

            Assert.That(EditorEventStream.Since(0, null, 0, out _, out _)[0].timestamp,
                Is.GreaterThan(0), "a client needs to know how stale an event is");
        }

        [Test]
        public void CompileCycle_ProducesStructuredFinishedData_AndCapsErrorsAtFifty()
        {
            EditorEventSources.ResetCompileCycle();

            var messages = new UnityEditor.Compilation.CompilerMessage[55];
            for (var i = 0; i < 53; i++)
            {
                messages[i] = new UnityEditor.Compilation.CompilerMessage
                {
                    type = UnityEditor.Compilation.CompilerMessageType.Error,
                    file = $"Assets/Script{i}.cs",
                    line = i + 1,
                    column = 3,
                    message = $"CS000{i}: error"
                };
            }
            for (var i = 53; i < 55; i++)
            {
                messages[i] = new UnityEditor.Compilation.CompilerMessage
                {
                    type = UnityEditor.Compilation.CompilerMessageType.Warning,
                    file = $"Assets/Warn{i}.cs",
                    line = 1,
                    column = 1,
                    message = "CS0168: warning"
                };
            }

            EditorEventSources.RecordAssemblyMessages("Assembly-CSharp", messages, out var errCount, out var firstErr);
            Assert.That(errCount, Is.EqualTo(53));
            Assert.That(firstErr, Is.EqualTo("CS0000: error"));

            var json = EditorEventSources.SnapshotAndResetCompileCycleJson();
            var parsed = UnityEngine.JsonUtility.FromJson<CompileFinishedData>(json);

            Assert.That(parsed.errorCount, Is.EqualTo(53));
            Assert.That(parsed.warningCount, Is.EqualTo(2));
            Assert.That(parsed.truncated, Is.True);
            Assert.That(parsed.failedAssemblies, Is.EqualTo(new[] { "Assembly-CSharp" }));
            Assert.That(parsed.errors.Length, Is.EqualTo(EditorEventSources.MaxCompileFinishedErrors));
            Assert.That(parsed.errors[0].assembly, Is.EqualTo("Assembly-CSharp"));
            Assert.That(parsed.errors[0].file, Is.EqualTo("Assets/Script0.cs"));
            Assert.That(parsed.errors[0].line, Is.EqualTo(1));
            Assert.That(parsed.errors[0].column, Is.EqualTo(3));

            var emptyJson = EditorEventSources.SnapshotAndResetCompileCycleJson();
            var emptyParsed = UnityEngine.JsonUtility.FromJson<CompileFinishedData>(emptyJson);
            Assert.That(emptyParsed.errorCount, Is.Zero);
            Assert.That(emptyParsed.warningCount, Is.Zero);
            Assert.That(emptyParsed.truncated, Is.False);
            Assert.That(emptyParsed.failedAssemblies, Is.Empty);
            Assert.That(emptyParsed.errors, Is.Empty);
        }

        [Test]
        public void CompileCycle_PublishedAndPolled_PreservesQuotesBackslashesAndNewlines()
        {
            EditorEventSources.ResetCompileCycle();
            var specialMessage = "CS1002: expected \";\" near C:\\temp\\Foo.cs\nline2";
            var messages = new[]
            {
                new UnityEditor.Compilation.CompilerMessage
                {
                    type = UnityEditor.Compilation.CompilerMessageType.Error,
                    file = "Assets\\Scripts\\Foo.cs",
                    line = 42,
                    column = 7,
                    message = specialMessage
                }
            };

            EditorEventSources.RecordAssemblyMessages("Assembly-CSharp", messages, out _, out _);
            var json = EditorEventSources.SnapshotAndResetCompileCycleJson();
            EditorEventStream.Publish("compile.finished", "Script compilation finished.", json);

            var polled = EditorEventStream.Since(0, new[] { "compile.finished" }, 0, out _, out _);
            Assert.That(polled.Length, Is.EqualTo(1));

            var parsed = UnityEngine.JsonUtility.FromJson<CompileFinishedData>(polled[0].data);
            Assert.That(parsed.errorCount, Is.EqualTo(1));
            Assert.That(parsed.errors.Length, Is.EqualTo(1));
            Assert.That(parsed.errors[0].file, Is.EqualTo("Assets\\Scripts\\Foo.cs"));
            Assert.That(parsed.errors[0].message, Is.EqualTo(specialMessage));
        }

        [Test]
        public void AssetImportHandler_HasTopLevelJsonKey_DistinguishesExplicitPathsFromPathValues()
        {
            Assert.That(AssetImportHandler.HasTopLevelJsonKey("", "paths"), Is.False);
            Assert.That(AssetImportHandler.HasTopLevelJsonKey("{}", "paths"), Is.False);
            Assert.That(AssetImportHandler.HasTopLevelJsonKey("{\"path\":\"Assets/paths/foo.cs\"}", "paths"), Is.False);
            Assert.That(AssetImportHandler.HasTopLevelJsonKey("{\"\\u0070ath\":\"Assets/paths/foo.cs\"}", "paths"), Is.False);
            Assert.That(AssetImportHandler.HasTopLevelJsonKey("{\"paths\":[]}", "paths"), Is.True);
            Assert.That(AssetImportHandler.HasTopLevelJsonKey("{\"\\u0070aths\":[]}", "paths"), Is.True);
            Assert.That(AssetImportHandler.HasTopLevelJsonKey("{\"paths\" : [\"Assets/A.cs\"]}", "paths"), Is.True);
        }

        [Test]
        public void AssetImportHandler_RejectsExplicitEmptyPaths_AndConflictingPathAndPaths()
        {
            var handler = new AssetImportHandler();

            var emptyEx = Assert.ThrowsAsync<CommandFailedException>(async () =>
                await ((ICommandHandler)handler).ExecuteAsync(
                    new UniCli.Protocol.CommandRequest { command = "AssetDatabase.Import", data = "{\"paths\":[]}" },
                    System.Threading.CancellationToken.None));
            var emptyData = (AssetImportResponse)emptyEx.ResponseData;
            Assert.That(emptyData.refreshed, Is.False);
            Assert.That(emptyData.importedCount, Is.Zero);

            var escapedEmptyEx = Assert.ThrowsAsync<CommandFailedException>(async () =>
                await ((ICommandHandler)handler).ExecuteAsync(
                    new UniCli.Protocol.CommandRequest { command = "AssetDatabase.Import", data = "{\"\\u0070aths\":[]}" },
                    System.Threading.CancellationToken.None));
            var escapedEmptyData = (AssetImportResponse)escapedEmptyEx.ResponseData;
            Assert.That(escapedEmptyData.refreshed, Is.False);
            Assert.That(escapedEmptyData.importedCount, Is.Zero);

            var conflictEx = Assert.ThrowsAsync<CommandFailedException>(async () =>
                await ((ICommandHandler)handler).ExecuteAsync(
                    new UniCli.Protocol.CommandRequest
                    {
                        command = "AssetDatabase.Import",
                        data = "{\"path\":\"Assets/A.cs\",\"paths\":[\"Assets/B.cs\"]}"
                    },
                    System.Threading.CancellationToken.None));
            var conflictData = (AssetImportResponse)conflictEx.ResponseData;
            Assert.That(conflictData.refreshed, Is.False);
        }

        [Test]
        public void AssetImportHandler_TryValidateAssetPath_RejectsUnsupportedRootsMissingPathsAndTraversal()
        {
            Assert.That(AssetImportHandler.TryValidateAssetPath("ProjectSettings/TagManager.asset", out _, out var rootErr), Is.False);
            Assert.That(rootErr, Does.Contain("Unsupported asset path root"));

            Assert.That(AssetImportHandler.TryValidateAssetPath("Assets/../ProjectSettings/TagManager.asset", out _, out var travErr1), Is.False);
            Assert.That(travErr1, Does.Contain("traversal"));

            Assert.That(AssetImportHandler.TryValidateAssetPath("Assets/./Foo.cs", out _, out var travErr2), Is.False);
            Assert.That(travErr2, Does.Contain("traversal"));

            Assert.That(AssetImportHandler.TryValidateAssetPath("Assets/DoesNotExist_12345.cs", out _, out var missingAssetErr), Is.False);
            Assert.That(missingAssetErr, Does.Contain("Asset path not found"));

            Assert.That(AssetImportHandler.TryValidateAssetPath("Packages/com.missing.pkg/Foo.cs", out _, out var missingPkgErr), Is.False);
            Assert.That(missingPkgErr, Does.Contain("Package asset path not found"));

            Assert.That(AssetImportHandler.TryValidateAssetPath("Assets/Bad\0Name.cs", out _, out var nulErr), Is.False);
            Assert.That(nulErr, Does.Contain("control character"));
        }

        [Test]
        public void AssetImportHandler_LogMentionsAssetPath_RespectsQuotesAndStrictBoundaries()
        {
            Assert.That(AssetImportHandler.LogMentionsAssetPath("Failed to import 'Assets/Foo.asset': bad", "Assets/Foo.asset"), Is.True);
            Assert.That(AssetImportHandler.LogMentionsAssetPath("Assets/Foo.asset: error CS1001", "Assets/Foo.asset"), Is.True);
            Assert.That(AssetImportHandler.LogMentionsAssetPath("Assets/Foo.asset.backup: bad", "Assets/Foo.asset"), Is.False);
            Assert.That(AssetImportHandler.LogMentionsAssetPath("OtherAssets/Foo.asset: bad", "Assets/Foo.asset"), Is.False);
            Assert.That(AssetImportHandler.LogMentionsAssetPath("Failed to import 'Assets/Foo.asset #2.asset': bad", "Assets/Foo.asset"), Is.False);
            Assert.That(AssetImportHandler.LogMentionsAssetPath("Failed to import 'Assets/Foo.asset #2.asset': bad", "Assets/Foo.asset #2.asset"), Is.True);
            Assert.That(AssetImportHandler.LogMentionsAssetPath("Error in Assets/Blue Team/Foo.asset: bad", "Assets/Blue"), Is.False);
            Assert.That(AssetImportHandler.LogMentionsAssetPath("Failed to import Assets/Blue(Team A)/Foo.asset: bad", "Assets/Blue"), Is.False);
            Assert.That(AssetImportHandler.LogMentionsAssetPath("Assets/Foo.cs(12,3): error CS1001", "Assets/Foo.cs"), Is.True);
        }

        [Test]
        public void AssetImportHandler_ResolveBatchResults_AttributesQuotedSpacePathOnlyToExactItem()
        {
            var rawPaths = new[] { "Assets/Foo.asset", "Assets/Foo.asset #2.asset" };
            var normalized = new[] { "Assets/Foo.asset", "Assets/Foo.asset #2.asset" };
            var isFolder = new[] { false, false };
            var queued = new[] { true, true };
            var preResults = new AssetImportResult[2];
            var loggedErrors = new[] { "Failed to import 'Assets/Foo.asset #2.asset': bad" };

            var response = AssetImportHandler.ResolveBatchResults(
                rawPaths, normalized, isFolder, queued, preResults, loggedErrors, (_, __) => "");

            Assert.That(response.importedCount, Is.EqualTo(1));
            Assert.That(response.failedCount, Is.EqualTo(1));
            Assert.That(response.refreshed, Is.True);
            Assert.That(response.results[0].success, Is.True);
            Assert.That(response.results[1].success, Is.False);
        }

        [Test]
        public void AssetImportHandler_ResolveBatchResults_FailsClosedOnUnqueuedSpaceSubpathAndEmptyErrorLog()
        {
            var rawPaths = new[] { "Assets/Blue", "Assets/Other.asset" };
            var normalized = new[] { "Assets/Blue", "Assets/Other.asset" };
            var isFolder = new[] { true, false };
            var queued = new[] { true, true };
            var preResults = new AssetImportResult[2];

            var spaceSubpathResp = AssetImportHandler.ResolveBatchResults(
                rawPaths, normalized, isFolder, queued, preResults,
                new[] { "Failed to import Assets/Blue Team/Foo.asset: bad" },
                (_, __) => "");
            Assert.That(spaceSubpathResp.importedCount, Is.Zero);
            Assert.That(spaceSubpathResp.failedCount, Is.EqualTo(2));
            Assert.That(spaceSubpathResp.refreshed, Is.False);

            var emptyLogResp = AssetImportHandler.ResolveBatchResults(
                rawPaths, normalized, isFolder, queued, preResults,
                new[] { "" },
                (_, __) => "");
            Assert.That(emptyLogResp.importedCount, Is.Zero);
            Assert.That(emptyLogResp.failedCount, Is.EqualTo(2));
            Assert.That(emptyLogResp.refreshed, Is.False);
            Assert.That(emptyLogResp.results[0].error, Does.Contain("(empty error log)"));

            var parenUnquotedResp = AssetImportHandler.ResolveBatchResults(
                new[] { "Assets/Blue", "Assets/B.asset" },
                new[] { "Assets/Blue", "Assets/B.asset" },
                new[] { true, false },
                new[] { true, true },
                new AssetImportResult[2],
                new[] { "Failed to import Assets/Blue(Team A)/Foo.asset: bad" },
                (_, __) => "");
            Assert.That(parenUnquotedResp.importedCount, Is.Zero);
            Assert.That(parenUnquotedResp.failedCount, Is.EqualTo(2));
            Assert.That(parenUnquotedResp.refreshed, Is.False);

            var parenQuotedResp = AssetImportHandler.ResolveBatchResults(
                new[] { "Assets/Blue", "Assets/B.asset" },
                new[] { "Assets/Blue", "Assets/B.asset" },
                new[] { true, false },
                new[] { true, true },
                new AssetImportResult[2],
                new[] { "Failed to import 'Assets/Blue(Team A)/Foo.asset': bad" },
                (_, __) => "");
            Assert.That(parenQuotedResp.importedCount, Is.Zero);
            Assert.That(parenQuotedResp.failedCount, Is.EqualTo(2));
            Assert.That(parenQuotedResp.refreshed, Is.False);
        }

        [Test]
        public void AssetImportHandler_ResolveBatchResults_FailsClosedOnUnattributedImporterError()
        {
            var rawPaths = new[] { "Assets/A.asset", "Assets/B.asset" };
            var normalized = new[] { "Assets/A.asset", "Assets/B.asset" };
            var isFolder = new[] { false, false };
            var queued = new[] { true, true };
            var preResults = new AssetImportResult[2];
            var loggedErrors = new[] { "ScriptedImporter failed with an internal error" };

            var response = AssetImportHandler.ResolveBatchResults(
                rawPaths,
                normalized,
                isFolder,
                queued,
                preResults,
                loggedErrors,
                (_, __) => "");

            Assert.That(response.importedCount, Is.Zero);
            Assert.That(response.failedCount, Is.EqualTo(2));
            Assert.That(response.refreshed, Is.False);
            Assert.That(response.results[0].success, Is.False);
            Assert.That(response.results[1].success, Is.False);
            Assert.That(response.results[0].error, Does.Contain("Unattributed import error"));
        }
    }
}

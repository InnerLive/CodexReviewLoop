using Xunit;

namespace ReviewLoop.Tests;

public sealed class TransportLive
{
    sealed class LiveFactAttribute : FactAttribute
    {
        public LiveFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("CODEX_REVIEW_LOOP_LIVE") != "1" ||
                Environment.GetEnvironmentVariable("CI") != null)
                Skip = "Opt in locally with CODEX_REVIEW_LOOP_LIVE=1 for three authenticated CLI calls on synthetic data.";
        }
    }

    [LiveFact]
    public void NativeReviewAndSameThreadStructuredClassificationsPreserveSyntheticRepository()
    {
        var root = Directory.CreateTempSubdirectory("reviewloop-live-");
        try
        {
            var repo = Directory.CreateDirectory(Path.Combine(root.FullName, "example")).FullName;
            var client = new GitClient("git", ProcessRunner.CheckCommandLine);
            string Git(params string[] args)
            {
                var response = client.Run(["-C", repo, .. args]);
                Assert.True(response.ExitCode == 0, Safe.Text(response.Stderr));
                return response.Stdout.TrimEnd();
            }
            // Never inherit a caller's repository identity or index.
            foreach (var name in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_OBJECT_DIRECTORY", "GIT_COMMON_DIR" })
                Assert.Null(Environment.GetEnvironmentVariable(name));
            Git("init", "-q", "-b", "fixture");
            foreach (var line in new[] { "An example.", "A small example." })
            {
                File.WriteAllText(Path.Join(repo, "README.md"), line + "\n");
                Git("add", "README.md");
                Git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "-c", "commit.gpgSign=false",
                    "commit", "-qm", "description");
            }
            var head = Git("rev-parse", "HEAD");
            var refs = Git("show-ref");
            void AssertUnchanged()
            {
                Assert.Equal(head, Git("rev-parse", "HEAD"));
                Assert.Empty(Git("status", "--porcelain", "--untracked-files=all"));
                Assert.Equal(refs, Git("show-ref"));
            }
            var preset = Configuration.Presets("Balanced");
            var reviewer = preset["Reviewer"];
            var classifier = preset["ReviewClassifier"];
            var paths = Path.Join(root.FullName, "logs");
            var review = CodexClient.Invoke(new CodexRequest("Reviewer", repo, reviewer.Model, reviewer.Thinking, "",
                paths, Mode: "Review", ReviewBase: Git("rev-parse", "HEAD^"), MaxAttempts: 1, InactivityTimeoutSeconds: 120));
            Assert.True(review.Success, review.FailureReason);
            Assert.NotEmpty(review.FinalMessage);
            AssertUnchanged();

            var request = new CodexRequest("ReviewClassifier", repo, classifier.Model, classifier.Thinking,
                "Classify the following synthetic review only. Use schemaVersion 1.0. No commands or file access. Review: No findings.",
                paths, SchemaPath: Path.Join(AppContext.BaseDirectory, "schemas", "review-classification-v1.schema.json"),
                MaxAttempts: 1, InactivityTimeoutSeconds: 120);
            var first = CodexClient.Invoke(request);
            Assert.True(first.Success, first.FailureReason);
            Assert.NotEmpty(first.ThreadId);
            Assert.False(first.StructuredResult!["hasFindings"]!.GetValue<bool>());
            AssertUnchanged();
            var again = CodexClient.Invoke(request with
            {
                Mode = "Resume",
                ThreadId = first.ThreadId,
                Prompt = "Classify only this new synthetic review. Use schemaVersion 1.0. No commands or file access. Review: [P1] Correct the broken link to the missing guide in README.md:2."
            });
            Assert.True(again.Success, again.FailureReason);
            Assert.Equal(first.ThreadId, again.ThreadId);
            Assert.True(again.StructuredResult!["hasFindings"]!.GetValue<bool>());
            AssertUnchanged();
        }
        finally
        {
            root.Refresh();
            Assert.Null(root.LinkTarget);
            root.Delete(true);
        }
    }
}

using AwesomeAssertions;
using NUnit.Framework;

namespace MobileJourneys.Tests;

/// <summary>
/// Round-trips the <see cref="FilesystemScreenshotStorage"/> contract against a real
/// temp directory. Mirrors the surface that <see cref="InMemoryScreenshotStorage"/>
/// is asserted against, so the two implementations stay behaviorally aligned. Where
/// the on-disk filename layout matters (e.g., for `--list-extraneous` output), this
/// test class also verifies the produced filenames directly.
/// </summary>
[TestFixture]
public sealed class FilesystemScreenshotStorageTests
{
	private string _tempRoot = null!;
	private FilesystemScreenshotStorage _storage = null!;

	[SetUp]
	public void SetUp()
	{
		_tempRoot = Path.Combine(Path.GetTempPath(), $"MobileJourneysTests-{Guid.NewGuid():N}");
		_ = Directory.CreateDirectory(_tempRoot);
		_storage = new(_tempRoot);
	}

	[TearDown]
	public void TearDown()
	{
		if (Directory.Exists(_tempRoot))
		{
			Directory.Delete(_tempRoot, recursive: true);
		}
	}

	private static TestStep K(string journey, string step) => new(TestDeviceConfigs.Ios, journey, step, journey);

	private string JourneyPath(string journeyName) => Path.Combine(_tempRoot, TestDeviceConfigs.Ios.Name, journeyName);

	private string FilePath(string journeyName, string fileName) => Path.Combine(JourneyPath(journeyName), fileName);

	[Test]
	public void WriteBaselineCreatesContainersAndPersistsBytes()
	{
		var bytes = new byte[] { 1, 2, 3, 4 };

		_storage.WriteBaseline(K("Journey", "01 Step"), bytes);

		_ = _storage.BaselineExists(K("Journey", "01 Step")).Should().BeTrue();
		_ = _storage.ReadBaseline(K("Journey", "01 Step")).Should().BeEquivalentTo(bytes);
		_ = File.Exists(FilePath("Journey", "01 Step.png")).Should().BeTrue();
	}

	[Test]
	public void WriteBaselineNestsContainerPathSegments()
	{
		_storage.WriteBaseline(new(TestDeviceConfigs.Ios, "Home/Menu", "02 Step", "About"), [0]);

		_ = File.Exists(Path.Combine(_tempRoot, TestDeviceConfigs.Ios.Name, "Home", "Menu", "02 Step.png"))
			.Should()
			.BeTrue();
	}

	[Test]
	public void FindExtraneousSkipsBaselinesInNestedContainers()
	{
		var definition = Dsl.Definition(
			new TestJourneyEnvironment(),
			[new TestExpectation("Start")],
			[],
			[
				Dsl.Branch(
					"Home",
					[],
					[Dsl.Branch("Menu", new JourneyStep(new Actions.None(), [new TestExpectation("Menu")]))]
				),
			]
		);
		FrameworkConfig config = new("Tests", [TestDeviceConfigs.Ios], [definition], 1);
		foreach (var (container, stepName) in config.Journeys.Single().ExpectedStepLocations(false))
		{
			_storage.WriteBaseline(new(TestDeviceConfigs.Ios, container, stepName, "Menu"), [0]);
		}

		_ = _storage.FindExtraneous(config, false).Should().BeEmpty();
	}

	[Test]
	public void WriteNewScreenshotProducesAttributedDotNewPng()
	{
		_storage.WriteNewScreenshot(K("Journey", "01 Step"), [0]);

		_ = File.Exists(FilePath("Journey", "01 Step [Journey].new.png")).Should().BeTrue();
	}

	[Test]
	public void WriteDiffImageEncodesPercentageInFileName()
	{
		_storage.WriteDiffImage(K("Journey", "01 Step"), pixelErrorPercentage: 5.123, pixelErrorCount: 42, [0]);

		_ = File.Exists(FilePath("Journey", "01 Step [Journey]_diff_5.123%_42px.png")).Should().BeTrue();
	}

	[Test]
	public void WriteFailScreenshotEncodesSuffixInFileName()
	{
		_storage.WriteFailScreenshot(K("Journey", "01 Step"), suffix: "CRASH", [0]);

		_ = File.Exists(FilePath("Journey", "01 Step [Journey]_FAIL_CRASH.png")).Should().BeTrue();
	}

	[Test]
	public void WriteCrashLogProducesUtf8TextFile()
	{
		_storage.WriteCrashLog(K("Journey", "01 Step"), "stack trace here");

		_ = File.ReadAllText(FilePath("Journey", "01 Step [Journey].CRASH.txt")).Should().Be("stack trace here");
	}

	[Test]
	public void HasFailureArtifactsTrueWhenAnyFailureKindPresent()
	{
		_storage.WriteNewScreenshot(K("Journey", "01 Step"), [0]);

		_ = _storage.HasFailureArtifacts(TestDeviceConfigs.Ios, TestJourneys.Single("Journey")).Should().BeTrue();
	}

	[Test]
	public void HasFailureArtifactsFalseWhenOnlyBaselinesPresent()
	{
		_storage.WriteBaseline(K("Journey", "01 Step"), [0]);

		_ = _storage.HasFailureArtifacts(TestDeviceConfigs.Ios, TestJourneys.Single("Journey")).Should().BeFalse();
	}

	[Test]
	public void DeleteFailureArtifactsForStepLeavesBaselineAndOtherStepsUntouched()
	{
		_storage.WriteBaseline(K("Journey", "01 Step"), [0]);
		_storage.WriteNewScreenshot(K("Journey", "01 Step"), [0]);
		_storage.WriteDiffImage(K("Journey", "01 Step"), 1.0, 1, [0]);
		_storage.WriteFailScreenshot(K("Journey", "01 Step"), "CRASH", [0]);
		_storage.WriteCrashLog(K("Journey", "01 Step"), "boom");
		_storage.WriteNewScreenshot(K("Journey", "02 Other"), [0]);

		_storage.DeleteFailureArtifactsForStep(K("Journey", "01 Step"));

		_ = File.Exists(FilePath("Journey", "01 Step.png")).Should().BeTrue();
		_ = File.Exists(FilePath("Journey", "01 Step [Journey].new.png")).Should().BeFalse();
		_ = File.Exists(FilePath("Journey", "02 Other [Journey].new.png")).Should().BeTrue();
	}

	[Test]
	public void DeleteFailureArtifactsForStepLeavesOtherJourneysArtifactsInSharedContainer()
	{
		var aboutStep = new TestStep(TestDeviceConfigs.Ios, "Home/Menu", "02 Step", "About");
		var contactStep = new TestStep(TestDeviceConfigs.Ios, "Home/Menu", "02 Step", "ContactUs");
		_storage.WriteNewScreenshot(aboutStep, [0]);
		_storage.WriteNewScreenshot(contactStep, [0]);

		_storage.DeleteFailureArtifactsForStep(aboutStep);

		var sharedDir = Path.Combine(_tempRoot, TestDeviceConfigs.Ios.Name, "Home", "Menu");
		_ = File.Exists(Path.Combine(sharedDir, "02 Step [About].new.png")).Should().BeFalse();
		_ = File.Exists(Path.Combine(sharedDir, "02 Step [ContactUs].new.png")).Should().BeTrue();
	}

	[Test]
	public void DeleteAllFailureArtifactsLeavesBaselinesIntact()
	{
		_storage.WriteBaseline(K("Journey", "01 Step"), [0]);
		_storage.WriteNewScreenshot(K("Journey", "01 Step"), [0]);
		_storage.WriteCrashLog(K("Journey", "01 Step"), "boom");

		_storage.DeleteAllFailureArtifacts(TestDeviceConfigs.Ios, TestJourneys.Single("Journey"));

		_ = File.Exists(FilePath("Journey", "01 Step.png")).Should().BeTrue();
		_ = File.Exists(FilePath("Journey", "01 Step [Journey].new.png")).Should().BeFalse();
		_ = File.Exists(FilePath("Journey", "01 Step [Journey].CRASH.txt")).Should().BeFalse();
	}

	[Test]
	public void DeleteFailureArtifactsForStepNoOpsWhenJourneyMissing()
	{
		Action act = () => _storage.DeleteFailureArtifactsForStep(K("Missing", "01 Step"));
		_ = act.Should().NotThrow();
	}

	[Test]
	public void FileVersionIsUnchangedWhenAFileIsRewrittenWithTheSameBytes()
	{
		_storage.WriteBaseline(K("Journey", "01 Step"), [1, 2, 3]);
		var before = _storage.FileVersion(TestDeviceConfigs.Ios, "Journey", "01 Step.png");

		_storage.WriteBaseline(K("Journey", "01 Step"), [1, 2, 3]);
		File.SetLastWriteTimeUtc(FilePath("Journey", "01 Step.png"), DateTime.UtcNow.AddDays(1));

		_ = _storage.FileVersion(TestDeviceConfigs.Ios, "Journey", "01 Step.png").Should().Be(before);
	}

	[Test]
	public void FileVersionChangesWhenAFileIsRewrittenWithDifferentBytesOfTheSameLength()
	{
		_storage.WriteBaseline(K("Journey", "01 Step"), [1, 2, 3]);
		var before = _storage.FileVersion(TestDeviceConfigs.Ios, "Journey", "01 Step.png");

		_storage.WriteBaseline(K("Journey", "01 Step"), [3, 2, 1]);

		_ = _storage.FileVersion(TestDeviceConfigs.Ios, "Journey", "01 Step.png").Should().NotBe(before);
	}

	[Test]
	public void FileVersionChangesWhenAJustWrittenFileIsRewrittenWithTheSameModifiedTime()
	{
		_storage.WriteBaseline(K("Journey", "01 Step"), [1, 2, 3]);
		var modified = File.GetLastWriteTimeUtc(FilePath("Journey", "01 Step.png"));
		var before = _storage.FileVersion(TestDeviceConfigs.Ios, "Journey", "01 Step.png");

		_storage.WriteBaseline(K("Journey", "01 Step"), [3, 2, 1]);
		File.SetLastWriteTimeUtc(FilePath("Journey", "01 Step.png"), modified);

		_ = _storage.FileVersion(TestDeviceConfigs.Ios, "Journey", "01 Step.png").Should().NotBe(before);
	}

	[Test]
	public void FileVersionChangesWhenAFileHashedLongAfterItWasWrittenIsRewritten()
	{
		_storage.WriteBaseline(K("Journey", "01 Step"), [1, 2, 3]);
		File.SetLastWriteTimeUtc(FilePath("Journey", "01 Step.png"), DateTime.UtcNow.AddHours(-1));
		var before = _storage.FileVersion(TestDeviceConfigs.Ios, "Journey", "01 Step.png");

		_storage.WriteBaseline(K("Journey", "01 Step"), [3, 2, 1]);

		_ = _storage.FileVersion(TestDeviceConfigs.Ios, "Journey", "01 Step.png").Should().NotBe(before);
	}

	[Test]
	public void FileVersionIsNotRecomputedWhileSizeAndModifiedTimeAreUnchanged()
	{
		var modified = DateTime.UtcNow.AddHours(-1);
		_storage.WriteBaseline(K("Journey", "01 Step"), [1, 2, 3]);
		File.SetLastWriteTimeUtc(FilePath("Journey", "01 Step.png"), modified);
		var before = _storage.FileVersion(TestDeviceConfigs.Ios, "Journey", "01 Step.png");

		_storage.WriteBaseline(K("Journey", "01 Step"), [3, 2, 1]);
		File.SetLastWriteTimeUtc(FilePath("Journey", "01 Step.png"), modified);

		_ = _storage.FileVersion(TestDeviceConfigs.Ios, "Journey", "01 Step.png").Should().Be(before);
	}

	[Test]
	public void FileVersionIsEmptyWhenTheFileIsMissing() =>
		_ = _storage.FileVersion(TestDeviceConfigs.Ios, "Journey", "01 Step.png").Should().BeEmpty();

	[Test]
	public void DefaultRootsUnderTestAssemblyProjectRootPath()
	{
		var defaultStorage = FilesystemScreenshotStorage.Default();

		_ = defaultStorage.RootDir.Should().EndWith($"{Path.DirectorySeparatorChar}Screenshots");
	}
}

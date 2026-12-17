using AwesomeAssertions;
using MobileJourneys.Actions;
using NUnit.Framework;

namespace MobileJourneys.Tests;

[TestFixture]
public sealed class TypeTextTests
{
	[TestCase("CardUse", "CardUser", true)]
	[TestCase("CrdUser", "CardUser", true)]
	[TestCase("CardUser", "CardUser", false)]
	[TestCase("", "CardUser", false)]
	[TestCase("••••••", "secret12", false)]
	[TestCase("090-1234-5678", "09012345678", false)]
	[TestCase("CardUserr", "CardUser", false)]
	[TestCase("CardUsre", "CardUser", false)]
	public void LacksKeystrokesOfFindsOnlyTextWithCharactersLeftOut(string shown, string typed, bool lacks) =>
		_ = TypeText.LacksKeystrokesOf(shown, typed).Should().Be(lacks);
}

namespace MobileJourneys.Actions;

/// <summary>
/// Focuses the target element, clears it and types the given text into it, then dismisses the
/// keyboard. Focus moves the way it does under a customer's finger, so an input left for the next
/// one sees its unfocus; setting text through the accessibility tree alone moves nothing.
/// </summary>
/// <remarks>
/// Text can lose characters on the way in, because the keyboard occasionally drops a keystroke. So the input is read
/// once the keyboard is gone, and text it shows with letters missing is typed again, up to <see cref="Attempts"/>
/// times in all, after which the step fails. On iOS, sending text that contains spaces is unreliable as well — the
/// XCUITest backend occasionally drops or duplicates space characters. Avoid spaces in test inputs where possible (use
/// no-space substitutes like <c>"TestUser"</c> instead of <c>"Test User"</c>).
/// </remarks>
/// <param name="AutomationId">The AutomationId of the input element.</param>
/// <param name="Text">The text to type. Avoid spaces on iOS.</param>
public sealed record TypeText(string AutomationId, string Text) : JourneyAction(AutomationId)
{
	/// <summary>How many times the text is typed at most.</summary>
	internal const int Attempts = 3;

	/// <inheritdoc/>
	public override void Execute(TestDriver driver)
	{
		var element = driver.FindElement(AutomationId);
		var shown = string.Empty;
		for (var attempt = 1; attempt <= Attempts; attempt++)
		{
			element.Click();
			element.Clear();
			element.SendKeys(Text);
			driver.DismissKeyboard();
			shown = element.Text;
			if (!LacksKeystrokesOf(shown, Text))
			{
				return;
			}

			driver.WriteToLog?.Invoke(
				$"{AutomationId}: typed '{Text}' but the input shows '{shown}' (attempt {attempt})"
			);
		}

		throw new InvalidOperationException(
			$"{AutomationId} still shows '{shown}' after '{Text}' was typed {Attempts} times."
		);
	}

	/// <summary>
	/// Checks whether an input shows typed text with some of its characters missing: some, but not all, of them, in
	/// order. An input that reformats or masks what is typed shows other characters, and doesn't count.
	/// </summary>
	/// <param name="shown">The input's text.</param>
	/// <param name="typed">The text typed into it.</param>
	/// <returns>Whether <paramref name="shown"/> is <paramref name="typed"/> with characters left out.</returns>
	internal static bool LacksKeystrokesOf(string shown, string typed)
	{
		var next = 0;
		foreach (var character in typed)
		{
			if (next < shown.Length && shown[next] == character)
			{
				next++;
			}
		}

		return shown.Length > 0 && shown.Length < typed.Length && next == shown.Length;
	}
}

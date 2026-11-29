using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HyperVManage.Helpers;
using Xunit;

namespace HyperVManage.Tests;

/// <summary>Item 8 of the 1.0.1 acceptance test: Escape moved the VM list's selection to the first
/// VM, through type-to-find. The keyboard test (KeyboardTests) presses the real keys.</summary>
public class TypeToFindTests
{
    [Theory]
    [InlineData("\u001b", true)]   // Escape
    [InlineData("\b", true)]       // Backspace
    [InlineData("\r", true)]       // Enter
    [InlineData("", false)]        // Alt+letter and Ctrl+letter: the letter is in SystemText or ControlText
    [InlineData("T", false)]
    [InlineData("t\u001b", false)]
    public void OnlyControlCharactersAreKeptFromTypeToFind(string text, bool kept) =>
        Assert.Equal(kept, TypeToFind.IsControlCharacters(text));

    /// <summary>The event itself, on a list: Escape's character is stopped; an Alt+letter's empty
    /// text goes on, so the text event that access keys and menus are read from still comes.</summary>
    [StaTheory]
    [InlineData("\u001b", true)]
    [InlineData("", false)]
    [InlineData("a", false)]
    public void OnAList_OnlyControlCharactersAreStopped(string text, bool stopped)
    {
        TestApp.Ensure();
        var list = new ListBox { ItemsSource = new[] { "first", "second" } };
        var args = new TextCompositionEventArgs(Keyboard.PrimaryDevice, new TextComposition(InputManager.Current, list, text))
        {
            RoutedEvent = UIElement.PreviewTextInputEvent,
        };
        list.RaiseEvent(args);
        Assert.Equal(stopped, args.Handled);
    }

    /// <summary>Not menus: they aren't Selectors, and their letters are their own.</summary>
    [StaFact]
    public void AMenu_IsLeftAlone()
    {
        TestApp.Ensure();
        var menu = new Menu();
        var args = new TextCompositionEventArgs(Keyboard.PrimaryDevice, new TextComposition(InputManager.Current, menu, "\u001b"))
        {
            RoutedEvent = UIElement.PreviewTextInputEvent,
        };
        menu.RaiseEvent(args);
        Assert.False(args.Handled);
    }
}

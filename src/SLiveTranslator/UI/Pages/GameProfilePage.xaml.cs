using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SLiveTranslator.Services;

namespace SLiveTranslator.UI.Pages;

public partial class GameProfilePage : Page
{
    public GameProfilePage() => InitializeComponent();

    void OnProgramsOpened(object sender, EventArgs e) => (DataContext as ProfileEditorViewModel)?.ProgramsOpened();

    /// <summary>On closing and not on each selection: the arrow keys move through the list before one is picked.</summary>
    void OnProgramsClosed(object sender, EventArgs e)
    {
        var picked = ProgramList.SelectedItem as RunningProgram;
        ProgramList.SelectedItem = null;
        (DataContext as ProfileEditorViewModel)?.ProgramsClosed(picked);
    }

    /// <summary>Typing into a cell selects its row, so Remove takes the row being edited.</summary>
    void OnGridFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is ItemsControl list && e.NewFocus is DependencyObject focused && ItemsControl.ContainerFromElement(list, focused) is ListViewItem row)
            row.IsSelected = true;
    }
}

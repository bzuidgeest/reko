using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Reko.Modern.Protocol;

namespace Reko.Modern.Avalonia;

// null dismisses the picker, Guid.Empty opens the existing file dialog.
internal sealed class ProjectPicker : DialogBase
{
    public ProjectPicker(MainViewModel workspace) : base("Shared projects", 630, 390)
    {
        MinWidth = 440;
        MinHeight = 250;
        var projects = new ListBox
        {
            ItemsSource = workspace.AvailableProjects,
            SelectedItem = workspace.AvailableProjects.FirstOrDefault(p => p.Id == workspace.SelectedSession?.Id),
            ItemTemplate = new FuncDataTemplate<SessionInfo>((session, _) =>
            {
                var path = session.ProjectPath ?? session.InputPath;
                return new StackPanel
                {
                    Margin = new Thickness(4),
                    Children =
                    {
                        new TextBlock { Text = Path.GetFileName(path), FontWeight = FontWeight.SemiBold },
                        new TextBlock { Text = path, TextTrimming = TextTrimming.CharacterEllipsis },
                        new TextBlock { Text = $"{session.AnalysisStage}   ·   Revision {session.Revision}   ·   {session.Id:N}", Opacity = 0.75 }
                    }
                };
            })
        };
        AutomationPropertiesHelper.SetName(projects, "Shared projects");
        var join = new Button { Content = "Join project", IsEnabled = projects.SelectedItem is SessionInfo, IsDefault = workspace.AvailableProjects.Count > 0 };
        var open = new Button { Content = "Open new project…", IsDefault = workspace.AvailableProjects.Count == 0 };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        void Join()
        {
            if (projects.SelectedItem is SessionInfo session) Close((Guid?)session.Id);
        }
        projects.SelectionChanged += (_, _) => join.IsEnabled = projects.SelectedItem is SessionInfo;
        projects.DoubleTapped += (_, _) => Join();
        join.Click += (_, _) => Join();
        cancel.Click += (_, _) => Close(null);
        open.Click += (_, _) => Close((Guid?)Guid.Empty);
        var empty = new TextBlock
        {
            Text = "No shared projects yet. Open a file to start one.",
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false, IsVisible = projects.ItemCount == 0
        };
        projects.PropertyChanged += (_, e) =>
        {
            if (e.Property == ItemsControl.ItemCountProperty) empty.IsVisible = projects.ItemCount == 0;
        };
        var heading = new TextBlock
        {
            Text = "Join a project on this host or open a binary or project file.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12)
        };
        var actions = Buttons(cancel, open, join);
        actions.Margin = new Thickness(0, 12, 0, 0);
        DockPanel.SetDock(heading, global::Avalonia.Controls.Dock.Top);
        DockPanel.SetDock(actions, global::Avalonia.Controls.Dock.Bottom);
        Content = new DockPanel { Margin = new Thickness(16), Children = { heading, actions, new Panel { Children = { projects, empty } } } };
    }
}

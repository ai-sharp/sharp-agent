namespace SharpAgent;

public partial class MainWindow
{
    int _gitBranchRequest;

    async Task<LocalProjectContext.GitBranches?> RefreshGitBranchAsync(bool openMenu = false)
    {
        int request = ++_gitBranchRequest;
        if (!_startupChatReady || !_agent.WorkMode) return null;
        var context = _toolContext;
        var folder = context.WorkingDirectory;
        LocalProjectContext.GitBranches? branches = null;
        try { branches = await Task.Run(() => LocalProjectContext.ReadBranchesAsync(context, folder, openMenu)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ToolException or ArgumentException)
        {
            if (openMenu && request == _gitBranchRequest) ShowToast(ex.Message, ToastKind.Warning);
            return null;
        }
        if (request != _gitBranchRequest) return null;
        var current = branches?.Current;
        GitBranchButton.Visibility = VisibleIf(current != null);
        GitBranchText.Text = current ?? "";
        if (current != null) SetHint(GitBranchButton, Tr($"Ветка Git: {current}. Выбрать ветку", $"Git branch: {current}. Choose branch"));
        return branches;
    }

    async void GitBranch_Click(object sender, RoutedEventArgs e)
    {
        if (WaitForChatFile(ChatFileBusy)) return;
        var folder = _toolContext.WorkingDirectory;
        if (await RefreshGitBranchAsync(openMenu: true) is not { } branches || !GitBranchButton.IsVisible || !IsActive) return;
        var menu = new ContextMenu { PlacementTarget = GitBranchButton, Placement = PlacementMode.Top, MaxHeight = 360, MaxWidth = 480 };
        foreach (var branch in branches.Names.Prepend(branches.Current).Distinct(StringComparer.Ordinal))
        {
            var item = FileActions.Item(branch.Replace("_", "__"), null,
                () => _ = RunChatOperationAsync(() => SwitchGitBranchAsync(folder, branches.Root, branch)));
            item.IsChecked = branch == branches.Current;
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    async Task SwitchGitBranchAsync(string folder, string root, string branch)
    {
        if (AnyRunning)
        {
            ShowToast(Tr("Переключение ветки доступно после завершения задач агента.", "You can switch branches after the agent finishes its tasks."), ToastKind.Warning);
            return;
        }
        if (!PathHelper.SamePath(folder, _toolContext.WorkingDirectory)) return;
        try
        {
            var error = await Task.Run(() => LocalProjectContext.SwitchBranchAsync(_toolContext, folder, root, branch));
            if (error != null) ShowToast(Tr("Не удалось переключить ветку. ", "Could not switch branches. ") + error, ToastKind.Error);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ToolException or ArgumentException)
        {
            ShowToast(Tr("Не удалось переключить ветку. ", "Could not switch branches. ") + ex.Message, ToastKind.Error);
        }
        await RefreshGitBranchAsync();
    }
}

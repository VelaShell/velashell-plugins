using Avalonia.Controls;
using VelaShell.Plugin.Mongo.Ui;

namespace VelaShell.Plugin.Mongo.Tests;

[TestClass]
public sealed class TabMenuTests
{
    [TestMethod]
    public void Tab_context_menu_exposes_batch_close_actions_and_closes_relative_tabs() => Screens.OnUi(async () =>
    {
        await TestServer.RequireAsync();
        await using Workbench bench = await Screens.OpenWorkbenchAsync();
        bench.Session.OpenQuery(Screens.Database);
        bench.Session.OpenQuery(Screens.Database);
        bench.Session.OpenQuery(Screens.Database);
        await Screens.PumpAsync(10);

        QueryTabViewModel[] queries = [.. bench.ViewModel.Tabs.OfType<QueryTabViewModel>()];
        Assert.HasCount(3, queries);
        QueryTabViewModel target = queries[1];
        string[] labels = [.. bench.View.TabMenuItems(target).OfType<MenuItem>().Select(static item => item.Header as string ?? "")];
        Loc loc = bench.ViewModel.Loc;
        CollectionAssert.IsSubsetOf(
            new[] { loc["Tab_Close"], loc["Tab_CloseLeft"], loc["Tab_CloseRight"], loc["Tab_CloseOthers"], loc["Tab_CloseAll"] },
            labels);

        await bench.ViewModel.CloseTabsToLeftAsync(target);
        Assert.IsTrue(bench.ViewModel.Tabs.Contains(target));
        Assert.IsFalse(bench.ViewModel.Tabs.Contains(queries[0]));

        await bench.ViewModel.CloseTabsToRightAsync(target);
        Assert.HasCount(1, bench.ViewModel.Tabs.OfType<QueryTabViewModel>());
        Assert.AreSame(target, bench.ViewModel.ActiveTab);

        await bench.ViewModel.CloseOtherTabsAsync(target);
        Assert.HasCount(1, bench.ViewModel.Tabs);
        Assert.AreSame(target, bench.ViewModel.ActiveTab);

        bench.Session.OpenQuery(Screens.Database);
        bench.Session.OpenQuery(Screens.Database);
        await Screens.PumpAsync(5);
        await bench.ViewModel.CloseAllTabsAsync();
        Assert.IsEmpty(bench.ViewModel.Tabs);
    });
}

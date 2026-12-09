using WinNetManager.Core.Models;
using WinNetManager.Core.Storage;
using WinNetManager.Views;
using Xunit;

namespace WinNetManager.Tests;

public class AutomationEditTests
{
    [Fact]
    public void EditorDoesNotChangeLiveRuleBeforeSave()
    {
        var live = new AutomationRule();
        live.Condition.Children.Add(new PingFailCondition { TreatMissingAddressAsFailure = false });
        var draft = live.CopyForEdit();
        draft.Enabled = true;
        draft.Condition.Children.Clear();
        Assert.False(live.Enabled);
        Assert.Single(live.Condition.Children);
    }

    [Fact]
    public void EditorKeepsNestedGroupAndMissingAddressPolicy()
    {
        var inner = new ConditionGroup { Operator = LogicOperator.Or };
        inner.Children.Add(new AdapterUpCondition { AdapterId = "one" });
        var groupRow = ConditionRowViewModel.From(inner);
        Assert.False(groupRow.Editable);
        Assert.Same(inner, groupRow.ToCondition());
        var ping = new PingFailCondition { TreatMissingAddressAsFailure = false };
        Assert.False(Assert.IsType<PingFailCondition>(ConditionRowViewModel.From(ping).ToCondition()).TreatMissingAddressAsFailure);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"rules\":null}")]
    public void RefusesToOverwriteMalformedRuleDocuments(string original)
    {
        var dir = Directory.CreateTempSubdirectory("wnm-rules-");
        try
        {
            string path = Path.Combine(dir.FullName, "rules.json");
            File.WriteAllText(path, original);
            var store = new JsonRuleStore(path);
            Assert.Empty(store.Load());
            Assert.True(store.LastLoadFailed);
            Assert.Throws<InvalidDataException>(() => store.Save([]));
            Assert.Equal(original, File.ReadAllText(path));
        }
        finally { dir.Delete(true); }
    }
}

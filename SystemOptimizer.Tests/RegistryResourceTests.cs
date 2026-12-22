using Microsoft.Win32;
using SystemOptimizer.Core.RegistryOperations;

namespace SystemOptimizer.Tests;

[TestClass]
public class RegistryResourceTests
{
    private sealed class RegistryTree : IRegistryTree
    {
        public Dictionary<string, Dictionary<string, RegistryValueData>> Keys = new(StringComparer.OrdinalIgnoreCase);
        public List<string> DeletionRequests = [];
        public void EnsureKey(string path)
        {
            string key = "";
            foreach (var part in path.Split('\\'))
            {
                key = key.Length == 0 ? part : key + "\\" + part;
                Keys.TryAdd(key, new(StringComparer.OrdinalIgnoreCase));
            }
        }
        public bool KeyExists(string path) => Keys.ContainsKey(path);
        public RegistryValueData? ReadDefault(string path) => Keys.GetValueOrDefault(path)?.GetValueOrDefault("");
        public void WriteDefault(string path, RegistryValueData data) { EnsureKey(path); Keys[path][""] = data; }
        public void DeleteDefault(string path) => Keys.GetValueOrDefault(path)?.Remove("");
        public void DeleteKeyIfEmpty(string path)
        {
            DeletionRequests.Add(path);
            if (Keys.TryGetValue(path, out var values) && values.Count == 0 &&
                !Keys.Keys.Any(k => k.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase))) Keys.Remove(path);
        }
    }

    [TestMethod]
    public void CaptureAndRestore_RemoveOnlyKeysAbsentBeforeApply()
    {
        var tree = new RegistryTree();
        tree.EnsureKey(@"Software\Classes\CLSID");
        var store = new WindowsClassicMenuStore(tree);
        var original = store.Capture();
        store.Apply();
        store.Restore(original);
        Assert.IsTrue(tree.KeyExists(@"Software\Classes\CLSID"));
        Assert.IsFalse(tree.KeyExists(ClassicMenuTarget.Key));
        CollectionAssert.AreEqual(original.MissingKeys.Reverse().ToArray(), tree.DeletionRequests);
    }

    [TestMethod]
    public void OriginallyEmptyKey_IsPreservedAfterRestoration()
    {
        var tree = new RegistryTree();
        tree.EnsureKey(ClassicMenuTarget.Key);
        var store = new WindowsClassicMenuStore(tree);
        var original = store.Capture();
        store.Apply();
        store.Restore(original);
        Assert.IsTrue(tree.KeyExists(ClassicMenuTarget.Key));
        Assert.IsNull(tree.ReadDefault(ClassicMenuTarget.Key));
        Assert.AreEqual(0, tree.DeletionRequests.Count);
    }

    [TestMethod]
    public void NewlyAddedSiblingData_IsNotDeletedDuringRestore()
    {
        var tree = new RegistryTree();
        tree.EnsureKey(@"Software\Classes\CLSID");
        var store = new WindowsClassicMenuStore(tree);
        var original = store.Capture();
        store.Apply();
        tree.Keys[ClassicMenuTarget.Key]["unrelated"] = new(RegistryValueKind.String, "keep");
        store.Restore(original);
        Assert.IsNull(tree.ReadDefault(ClassicMenuTarget.Key));
        Assert.AreEqual("keep", tree.Keys[ClassicMenuTarget.Key]["unrelated"].Text);
    }

    [TestMethod]
    public void RestoreExistingValue_PreservesItsTypeAndOtherValues()
    {
        var tree = new RegistryTree();
        var old = new RegistryValueData(RegistryValueKind.ExpandString, "%TEMP%\\original");
        tree.WriteDefault(ClassicMenuTarget.Key, old);
        tree.Keys[ClassicMenuTarget.Key]["sibling"] = new(RegistryValueKind.DWord, Number: 123);
        var store = new WindowsClassicMenuStore(tree);
        var original = store.Capture();
        store.Apply();
        store.Restore(original);
        Assert.IsTrue(old.SameAs(tree.ReadDefault(ClassicMenuTarget.Key)));
        Assert.AreEqual(123L, tree.Keys[ClassicMenuTarget.Key]["sibling"].Number);
        Assert.AreEqual(0, tree.DeletionRequests.Count);
    }
}

using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.App.Essentials;
using PCL.Core.App.Localization;

namespace PCL.Core.Test;

[TestClass]
public class MoliCustomizationTest
{
    [TestMethod]
    public void BrandRewriterReplacesPclCeVariants()
    {
        Assert.AreEqual("关于 PCL_Moli", MoliBrandRewriter.Rewrite("Main.Menu.About", "关于 PCL CE"));
        Assert.AreEqual("PCL_Moli", MoliBrandRewriter.Rewrite("Any.Key", "Plain Craft Launcher Community Edition"));
        Assert.AreEqual("PCL_Moli 启动", MoliBrandRewriter.Rewrite("Any.Key", "PCL2-CE 启动"));
    }

    [TestMethod]
    public void BrandRewriterPreservesLegalAttributionKeys()
    {
        const string legal = "PCL CE 由 PCL-Community 开发";
        Assert.AreEqual(legal, MoliBrandRewriter.Rewrite("Setup.About.Legal.CopyrightText", legal));
        Assert.AreEqual(legal, MoliBrandRewriter.Rewrite("Setup.About.Community.Info", legal));
    }

    [TestMethod]
    public void ReplaceDirectoryOverwritesAppFilesAndPreservesUserData()
    {
        var root = Path.Combine(Path.GetTempPath(), "pcl_moli_update_test_" + Guid.NewGuid().ToString("N"));
        var target = Path.Combine(root, "app");
        var staging = Path.Combine(root, "staging");
        try
        {
            Directory.CreateDirectory(Path.Combine(target, "PCL"));
            Directory.CreateDirectory(Path.Combine(staging, "runtimes", "win-x64"));
            File.WriteAllText(Path.Combine(target, "PCL", "Setup.ini"), "user-config");
            File.WriteAllText(Path.Combine(target, "PCL.Launcher.dll"), "old-dll");
            File.WriteAllText(Path.Combine(staging, "PCL.Launcher.dll"), "new-dll");
            File.WriteAllText(Path.Combine(staging, "runtimes", "win-x64", "native.dll"), "native-bin");

            var ex = UpdateHelper.ReplaceDirectory(staging, target);
            Assert.IsNull(ex);
            Assert.AreEqual("new-dll", File.ReadAllText(Path.Combine(target, "PCL.Launcher.dll")));
            Assert.AreEqual("native-bin", File.ReadAllText(Path.Combine(target, "runtimes", "win-x64", "native.dll")));
            Assert.AreEqual("user-config", File.ReadAllText(Path.Combine(target, "PCL", "Setup.ini")));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }
}

using System.Text;
using Framework.UI;
using NUnit.Framework;
using TMPro;
using UnityEditor;

namespace Game.Template.Tests
{
    /// <summary>
    /// 入库 CJK 回退字体（Assets/FrameworkTemplate/Fonts/Committed）回归测试：
    /// ① 预热后动态补字跨页不再触发 TMP 3.0.7 的 SetupNewAtlasTexture 空引用；
    /// ② 资产参数（采样字号、构建时清空动态数据）符合 CjkFallbackFontBuilder 的约定。
    /// 跨页测试在资产的临时副本上做，不改动入库资产。
    /// </summary>
    public class CjkFallbackFontTests
    {
        private const string CommittedPath = "Assets/FrameworkTemplate/Fonts/Committed/SourceHanSansSC SDF.asset";
        private const string TempFolder = "Assets/__CjkFontTest";

        [Test]
        public void 预热后_动态补字跨页不抛异常()
        {
            if (!AssetDatabase.IsValidFolder(TempFolder))
            {
                AssetDatabase.CreateFolder("Assets", "__CjkFontTest");
            }

            string copyPath = TempFolder + "/Copy.asset";
            try
            {
                Assert.IsTrue(AssetDatabase.CopyAsset(CommittedPath, copyPath), "复制入库字体资产失败");
                var copy = AssetDatabase.LoadAssetAtPath<TMP_FontAsset>(copyPath);
                Assert.IsNotNull(copy);
                Assert.IsTrue(TmpDynamicFontPrimer.Prime(copy), "入库字体应为动态多图集字体");

                // 取 2000 个连续汉字码位：子集到 GB2312 的源字体里约有数百个，足以写满第一页并翻页
                var sb = new StringBuilder();
                for (int cp = 0x4E00; cp < 0x4E00 + 2000; cp++)
                {
                    sb.Append((char)cp);
                }

                Assert.DoesNotThrow(() => copy.TryAddCharacters(sb.ToString(), out string _));
                Assert.That(copy.atlasTextureCount, Is.GreaterThan(1), "应已翻到第二页图集");
            }
            finally
            {
                AssetDatabase.DeleteAsset(TempFolder);
            }
        }

        [Test]
        public void 入库字体_采样字号与构建时清理设置()
        {
            var font = AssetDatabase.LoadAssetAtPath<TMP_FontAsset>(CommittedPath);
            Assert.IsNotNull(font);
            Assert.AreEqual(AtlasPopulationMode.Dynamic, font.atlasPopulationMode);
            Assert.That(font.faceInfo.pointSize, Is.LessThanOrEqualTo(48), "采样字号过大会让一页只装几十个汉字");
            Assert.IsTrue(new SerializedObject(font).FindProperty("m_ClearDynamicDataOnBuild").boolValue,
                "构建时应清空编辑器里动态补进的字形");
        }
    }
}

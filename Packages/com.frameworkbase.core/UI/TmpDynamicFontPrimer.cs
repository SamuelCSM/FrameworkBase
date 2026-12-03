using System.Collections.Generic;
using TMPro;
using UnityEngine;

namespace Framework.UI
{
    /// <summary>
    /// TMP 动态多图集字体预热（L1 框架 UI 能力）：场景加载前沿 TMP 默认字体及其回退链，
    /// 对每个"动态 + 多图集"字体读一次 <see cref="TMP_FontAsset.atlasTexture"/>。
    /// <para>
    /// 绕开 TMP 3.0.7 的缺陷：内部字段 <c>m_AtlasTexture</c> 不参与序列化，只在读 <c>atlasTexture</c> 属性时惰性赋值；
    /// 而第一页图集写满、开第二页时（<c>SetupNewAtlasTexture</c>）直接读该字段取名字。字体资产重载后若从没人读过该属性，
    /// 编辑器内一触发翻页就抛 NullReferenceException，并把半截状态写回已入库的字体资产。
    /// 出错分支包在 UNITY_EDITOR 内，正式包不受影响，但编辑器 Play 验收会被打成"有 Error"。
    /// </para>
    /// <para>预热只读属性、不改资产，可重复调用。业务运行期新挂入回退链的字体应自行调用 <see cref="Prime"/>。</para>
    /// </summary>
    public static class TmpDynamicFontPrimer
    {
        /// <summary>启动时预热全局字体链。</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void PrimeOnStartup()
        {
            PrimeAll();
        }

        /// <summary>
        /// 预热 TMP 默认字体、它的回退表以及 TMP 全局回退列表（递归、去重）。
        /// </summary>
        /// <returns>实际预热的字体数。</returns>
        public static int PrimeAll()
        {
            var visited = new HashSet<TMP_FontAsset>();
            int primed = 0;
            Visit(TMP_Settings.defaultFontAsset, visited, ref primed);
            List<TMP_FontAsset> globals = TMP_Settings.fallbackFontAssets;
            if (globals != null)
            {
                foreach (TMP_FontAsset font in globals)
                {
                    Visit(font, visited, ref primed);
                }
            }

            return primed;
        }

        /// <summary>
        /// 预热单个字体：仅对动态、启用多图集且首张图集存在的字体生效。
        /// </summary>
        /// <returns>是否执行了预热。</returns>
        public static bool Prime(TMP_FontAsset font)
        {
            if (font == null || font.atlasPopulationMode != AtlasPopulationMode.Dynamic || !font.isMultiAtlasTexturesEnabled)
            {
                return false;
            }

            Texture2D[] pages = font.atlasTextures;
            if (pages == null || pages.Length == 0 || pages[0] == null)
            {
                return false;
            }

            // 读属性即完成惰性赋值，返回值本身不需要
            return font.atlasTexture != null;
        }

        /// <summary>深度优先遍历字体及其回退表。</summary>
        private static void Visit(TMP_FontAsset font, HashSet<TMP_FontAsset> visited, ref int primed)
        {
            if (font == null || !visited.Add(font))
            {
                return;
            }

            if (Prime(font))
            {
                primed++;
            }

            if (font.fallbackFontAssetTable == null)
            {
                return;
            }

            foreach (TMP_FontAsset fallback in font.fallbackFontAssetTable)
            {
                Visit(fallback, visited, ref primed);
            }
        }
    }
}

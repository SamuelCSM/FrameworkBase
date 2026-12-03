using UnityEngine;

namespace Framework
{
    /// <summary>
    /// L1 世界空间到 UGUI 画布投影工具：负责把 3D 场景坐标零 GC 换算为指定容器 <see cref="RectTransform"/>
    /// 的局部锚点坐标，并提供基于相机景深的平滑缩放夹取，供头顶气泡、建造确认条与世界标记复用。
    /// </summary>
    public static class UIWorldUtility
    {
        /// <summary>
        /// 将 3D 世界坐标投影到指定 UI 容器的局部坐标系（兼容 <see cref="RenderMode.ScreenSpaceOverlay"/>
        /// 与 <see cref="RenderMode.ScreenSpaceCamera"/>）。当目标点位于世界相机近裁剪面后方时返回 false。
        /// </summary>
        /// <param name="worldCamera">渲染 3D 世界的场景相机。</param>
        /// <param name="targetCanvas">目标容器所属的根或层级 <see cref="Canvas"/>。</param>
        /// <param name="containerRect">承载跟随节点的父级 <see cref="RectTransform"/>。</param>
        /// <param name="worldPosition">3D 世界坐标。</param>
        /// <param name="localPoint">换算得到的容器局部坐标；失败时为 <see cref="Vector2.zero"/>。</param>
        /// <param name="depthDistance">目标点沿世界相机前向的深度距离（米）；失败时为 0。</param>
        /// <returns>目标点在相机前方且成功换算到容器局部坐标时返回 true。</returns>
        public static bool TryWorldToCanvasLocalPoint(
            Camera worldCamera,
            Canvas targetCanvas,
            RectTransform containerRect,
            Vector3 worldPosition,
            out Vector2 localPoint,
            out float depthDistance)
        {
            localPoint = Vector2.zero;
            depthDistance = 0f;

            if (worldCamera == null || containerRect == null)
            {
                return false;
            }

            Vector3 screenPoint = worldCamera.WorldToScreenPoint(worldPosition);
            // z <= 0 表示世界点落在相机背面或焦平面上，镜像投影到屏幕正中会产生幽灵气泡，须直接剔除
            if (screenPoint.z <= 0f)
            {
                return false;
            }

            depthDistance = screenPoint.z;
            Canvas rootCanvas = targetCanvas != null ? targetCanvas.rootCanvas : null;
            Camera uiCamera = rootCanvas != null && rootCanvas.renderMode != RenderMode.ScreenSpaceOverlay
                ? rootCanvas.worldCamera
                : null;

            return RectTransformUtility.ScreenPointToLocalPointInRectangle(
                containerRect,
                new Vector2(screenPoint.x, screenPoint.y),
                uiCamera,
                out localPoint);
        }

        /// <summary>
        /// 按世界点与相机的深度距离计算 UI 跟随节点的等比缩放系数，并夹取在 <paramref name="minScale"/> 与 <paramref name="maxScale"/> 之间。
        /// </summary>
        /// <param name="depthDistance">当前相机深度距离（米）。</param>
        /// <param name="referenceDistance">缩放系数为 1.0 时的基准距离（米）。</param>
        /// <param name="minScale">远景最小缩放下限。</param>
        /// <param name="maxScale">近景最大缩放上限。</param>
        /// <returns>夹取后的等比缩放值；输入非法时安全回退 1.0。</returns>
        public static float CalculateDistanceScale(
            float depthDistance,
            float referenceDistance,
            float minScale = 0.65f,
            float maxScale = 1.15f)
        {
            if (minScale > maxScale)
            {
                float swap = minScale;
                minScale = maxScale;
                maxScale = swap;
            }

            if (depthDistance <= 0.001f || referenceDistance <= 0.001f)
            {
                return Mathf.Clamp(1f, minScale, maxScale);
            }

            return Mathf.Clamp(referenceDistance / depthDistance, minScale, maxScale);
        }
    }
}

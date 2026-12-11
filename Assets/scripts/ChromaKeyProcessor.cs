using UnityEngine;

namespace GameAI.Scene25D
{
    /// <summary>
    /// Статический хелпер для удаления однотонного фона у сгенерированных 2D-спрайтов (пропсы и стены с окнами)
    /// по цвету углового пикселя [0, 0] с мягким порогом tolerance и сглаживанием краёв.
    /// </summary>
    public static class ChromaKeyProcessor
    {
        /// <summary>
        /// Возвращает true для категорий, которым нужна прозрачность фона ("prop" и "wall").
        /// Для полов ("floor") фон не вырезается.
        /// </summary>
        public static bool ShouldApplyChromaKey(string category)
        {
            if (string.IsNullOrWhiteSpace(category)) return false;

            string normalized = category.Trim().ToLowerInvariant();
            return normalized == "prop" || normalized == "wall";
        }

        /// <summary>
        /// Удаляет однотонный фон из Texture2D в альфа-канал (alpha = 0).
        /// Если исходная текстура не поддерживает альфу (например, RGB24) или нечитаема,
        /// автоматически создаёт и возвращает новую читаемую RGBA32-текстуру.
        /// </summary>
        /// <param name="source">Исходная текстура.</param>
        /// <param name="tolerance">Порог цветового расстояния [0..1] для полного удаления фона (рекомендуется 0.08–0.18).</param>
        /// <param name="edgeSoftness">Ширина мягкого перехода альфы на границе объекта [0..0.3].</param>
        /// <returns>Обработанная RGBA32-текстура с прозрачным фоном.</returns>
        public static Texture2D RemoveSolidBackground(
            Texture2D source,
            float tolerance = 0.12f,
            float edgeSoftness = 0.06f)
        {
            if (source == null || source.width == 0 || source.height == 0)
            {
                return source;
            }

            Texture2D target = EnsureReadableRgba32(source);
            Color32[] pixels = target.GetPixels32();
            if (pixels == null || pixels.Length == 0)
            {
                return target;
            }

            // Цвет фона берём по левому нижнему угловому пикселю [0, 0]
            Color32 key = pixels[0];
            if (key.a < 10)
            {
                // Угловой пиксель уже прозрачный — повторная очистка не требуется
                return target;
            }

            float clampedTolerance = Mathf.Clamp(tolerance, 0.005f, 0.9f);
            float clampedSoftness = Mathf.Clamp(edgeSoftness, 0.001f, 0.4f);

            // Нормированная дистанция в RGB: sqrt((dr^2 + dg^2 + db^2) / 3) лежит в [0..1]
            float tolSq = clampedTolerance * clampedTolerance * 3f;
            float outer = clampedTolerance + clampedSoftness;
            float outerSq = outer * outer * 3f;

            const float inv255 = 1f / 255f;
            float keyR = key.r * inv255;
            float keyG = key.g * inv255;
            float keyB = key.b * inv255;

            for (int i = 0; i < pixels.Length; i++)
            {
                Color32 p = pixels[i];
                if (p.a == 0) continue;

                float r = p.r * inv255;
                float g = p.g * inv255;
                float b = p.b * inv255;

                float dr = r - keyR;
                float dg = g - keyG;
                float db = b - keyB;
                float distSq = dr * dr + dg * dg + db * db;

                if (distSq <= tolSq)
                {
                    pixels[i] = new Color32(p.r, p.g, p.b, 0);
                }
                else if (distSq < outerSq)
                {
                    float dist = Mathf.Sqrt(distSq / 3f);
                    float t = Mathf.Clamp01((dist - clampedTolerance) / clampedSoftness);
                    float smoothAlpha = t * t * (3f - 2f * t); // SmoothStep

                    // Мягкое подавление цветового ореола фона на полупрозрачных граничных пикселях
                    float invAlpha = smoothAlpha > 0.05f ? 1f / smoothAlpha : 1f;
                    byte cleanR = (byte)Mathf.Clamp(Mathf.RoundToInt(((r - keyR * (1f - smoothAlpha)) * invAlpha) * 255f), 0, 255);
                    byte cleanG = (byte)Mathf.Clamp(Mathf.RoundToInt(((g - keyG * (1f - smoothAlpha)) * invAlpha) * 255f), 0, 255);
                    byte cleanB = (byte)Mathf.Clamp(Mathf.RoundToInt(((b - keyB * (1f - smoothAlpha)) * invAlpha) * 255f), 0, 255);
                    byte finalA = (byte)Mathf.Clamp(Mathf.RoundToInt(p.a * smoothAlpha), 0, 255);

                    pixels[i] = new Color32(cleanR, cleanG, cleanB, finalA);
                }
            }

            target.SetPixels32(pixels);
            target.Apply(updateMipmaps: true, makeNoLongerReadable: false);
            return target;
        }

        private static Texture2D EnsureReadableRgba32(Texture2D source)
        {
            bool hasAlphaFormat = source.format == TextureFormat.RGBA32 || source.format == TextureFormat.ARGB32;
            if (source.isReadable && hasAlphaFormat)
            {
                return source;
            }

            if (source.isReadable)
            {
                Texture2D copy = new Texture2D(source.width, source.height, TextureFormat.RGBA32, mipChain: true)
                {
                    name = source.name,
                    filterMode = source.filterMode,
                    wrapMode = source.wrapMode
                };
                copy.SetPixels32(source.GetPixels32());
                copy.Apply(updateMipmaps: true, makeNoLongerReadable: false);
                return copy;
            }

            // Безопасное копирование нечитаемой текстуры через временный RenderTexture
            RenderTexture rt = RenderTexture.GetTemporary(
                source.width,
                source.height,
                0,
                RenderTextureFormat.ARGB32,
                RenderTextureReadWrite.sRGB
            );
            RenderTexture previous = RenderTexture.active;
            Graphics.Blit(source, rt);
            RenderTexture.active = rt;

            Texture2D readable = new Texture2D(source.width, source.height, TextureFormat.RGBA32, mipChain: true)
            {
                name = source.name,
                filterMode = source.filterMode,
                wrapMode = source.wrapMode
            };
            readable.ReadPixels(new Rect(0, 0, source.width, source.height), 0, 0);
            readable.Apply(updateMipmaps: true, makeNoLongerReadable: false);

            RenderTexture.active = previous;
            RenderTexture.ReleaseTemporary(rt);
            return readable;
        }
    }
}

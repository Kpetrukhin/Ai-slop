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
            float edgeSoftness = 0.06f,
            float spillSuppression = 0.9f)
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

            int width = target.width;
            int height = target.height;

            // Определяем цвет фона по угловым пикселям (приоритет #00FF00 / консенсус углов)
            Color32 key = DetectBackgroundKeyColor(pixels, width, height);
            if (key.a < 10)
            {
                return target;
            }

            float clampedTolerance = Mathf.Clamp(tolerance, 0.005f, 0.9f);
            float clampedSoftness = Mathf.Clamp(edgeSoftness, 0.001f, 0.4f);
            float clampedSpill = Mathf.Clamp01(spillSuppression);

            // Нормированная дистанция в RGB: sqrt((dr^2 + dg^2 + db^2) / 3) лежит в [0..1]
            float tolSq = clampedTolerance * clampedTolerance * 3f;
            float outer = clampedTolerance + clampedSoftness;
            float outerSq = outer * outer * 3f;

            const float inv255 = 1f / 255f;
            float keyR = key.r * inv255;
            float keyG = key.g * inv255;
            float keyB = key.b * inv255;
            bool isGreenKey = keyG > keyR + 0.12f && keyG > keyB + 0.12f;

            // Проход 1: удаление основного однотонного фона в альфа-канал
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
                    pixels[i] = new Color32(0, 0, 0, 0);
                }
                else if (distSq < outerSq)
                {
                    float dist = Mathf.Sqrt(distSq / 3f);
                    float t = Mathf.Clamp01((dist - clampedTolerance) / clampedSoftness);
                    float smoothAlpha = t * t * (3f - 2f * t); // SmoothStep

                    float invAlpha = smoothAlpha > 0.05f ? 1f / smoothAlpha : 1f;
                    float cleanRf = (r - keyR * (1f - smoothAlpha)) * invAlpha;
                    float cleanGf = (g - keyG * (1f - smoothAlpha)) * invAlpha;
                    float cleanBf = (b - keyB * (1f - smoothAlpha)) * invAlpha;

                    if (isGreenKey && clampedSpill > 0f)
                    {
                        float maxRB = Mathf.Max(cleanRf, cleanBf);
                        if (cleanGf > maxRB)
                        {
                            cleanGf = Mathf.Lerp(cleanGf, maxRB, clampedSpill);
                        }
                    }

                    byte cleanR = (byte)Mathf.Clamp(Mathf.RoundToInt(cleanRf * 255f), 0, 255);
                    byte cleanG = (byte)Mathf.Clamp(Mathf.RoundToInt(cleanGf * 255f), 0, 255);
                    byte cleanB = (byte)Mathf.Clamp(Mathf.RoundToInt(cleanBf * 255f), 0, 255);
                    byte finalA = (byte)Mathf.Clamp(Mathf.RoundToInt(p.a * smoothAlpha), 0, 255);

                    pixels[i] = new Color32(cleanR, cleanG, cleanB, finalA);
                }
            }

            // Проход 2: очистка зелёного ореола (spill) по краям чёрного контура рядом с вырезанным фоном
            if (isGreenKey && clampedSpill > 0f)
            {
                RemoveGreenEdgeHalo(pixels, width, height, clampedSpill);
            }

            target.SetPixels32(pixels);
            target.Apply(updateMipmaps: true, makeNoLongerReadable: false);
            return target;
        }

        private static Color32 DetectBackgroundKeyColor(Color32[] pixels, int width, int height)
        {
            Color32 c0 = pixels[0];
            if (width <= 1 || height <= 1) return c0;

            Color32 c1 = pixels[width - 1];
            Color32 c2 = pixels[(height - 1) * width];
            Color32 c3 = pixels[height * width - 1];

            // Сначала проверяем, есть ли среди углов яркий хромакей #00FF00 или близкий к нему зелёный
            Color32[] corners = { c0, c1, c2, c3 };
            int sumR = 0, sumG = 0, sumB = 0, matchCount = 0;

            for (int i = 0; i < corners.Length; i++)
            {
                Color32 c = corners[i];
                if (c.a >= 200 && IsNearColor(c, c0, 38))
                {
                    sumR += c.r;
                    sumG += c.g;
                    sumB += c.b;
                    matchCount++;
                }
            }

            if (matchCount >= 2)
            {
                return new Color32(
                    (byte)(sumR / matchCount),
                    (byte)(sumG / matchCount),
                    (byte)(sumB / matchCount),
                    255
                );
            }

            // Если углы не совпали (объект задел угол [0,0]), ищем зелёный угол
            for (int i = 0; i < corners.Length; i++)
            {
                Color32 c = corners[i];
                if (c.a >= 200 && c.g > c.r + 45 && c.g > c.b + 45)
                {
                    return c;
                }
            }

            return c0;
        }

        private static bool IsNearColor(Color32 a, Color32 b, int maxChannelDiff)
        {
            return Mathf.Abs(a.r - b.r) <= maxChannelDiff &&
                   Mathf.Abs(a.g - b.g) <= maxChannelDiff &&
                   Mathf.Abs(a.b - b.b) <= maxChannelDiff;
        }

        private static void RemoveGreenEdgeHalo(Color32[] pixels, int width, int height, float spillSuppression)
        {
            const float inv255 = 1f / 255f;
            byte[] originalAlpha = new byte[pixels.Length];
            for (int i = 0; i < pixels.Length; i++)
            {
                originalAlpha[i] = pixels[i].a;
            }

            // Обрабатываем только 2-пиксельную границу вокруг прозрачного фона,
            // чтобы не затрагивать зелёные детали внутри самого спрайта
            bool[] isBoundary = new bool[pixels.Length];
            for (int y = 0; y < height; y++)
            {
                int rowOffset = y * width;
                for (int x = 0; x < width; x++)
                {
                    int idx = rowOffset + x;
                    if (originalAlpha[idx] == 0) continue;

                    if (HasTransparentNeighbor(originalAlpha, width, height, x, y, radius: 2))
                    {
                        isBoundary[idx] = true;
                    }
                }
            }

            for (int i = 0; i < pixels.Length; i++)
            {
                if (!isBoundary[i]) continue;

                Color32 p = pixels[i];
                float r = p.r * inv255;
                float g = p.g * inv255;
                float b = p.b * inv255;
                float maxRB = Mathf.Max(r, b);
                float greenExcess = g - maxRB;

                if (greenExcess <= 0.02f) continue;

                // Срезаем зелёный оттенок до нейтрального (для чёрного контура -> чистый тёмно-серый/чёрный)
                float cleanG = Mathf.Lerp(g, maxRB, spillSuppression);

                // Если граничный пиксель сильно зелёный и тёмный по R/B — мягко гасим его альфу
                float alphaFactor = 1f;
                if (greenExcess > 0.16f && maxRB < 0.25f)
                {
                    alphaFactor = Mathf.Clamp01(1f - (greenExcess - 0.16f) * 2.4f);
                }

                byte finalG = (byte)Mathf.Clamp(Mathf.RoundToInt(cleanG * 255f), 0, 255);
                byte finalA = (byte)Mathf.Clamp(Mathf.RoundToInt(p.a * alphaFactor), 0, 255);
                pixels[i] = new Color32(p.r, finalG, p.b, finalA);
            }
        }

        private static bool HasTransparentNeighbor(byte[] alphas, int width, int height, int x, int y, int radius)
        {
            int minX = Mathf.Max(0, x - radius);
            int maxX = Mathf.Min(width - 1, x + radius);
            int minY = Mathf.Max(0, y - radius);
            int maxY = Mathf.Min(height - 1, y + radius);

            for (int ny = minY; ny <= maxY; ny++)
            {
                int row = ny * width;
                for (int nx = minX; nx <= maxX; nx++)
                {
                    if (alphas[row + nx] < 230)
                    {
                        return true;
                    }
                }
            }

            return false;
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

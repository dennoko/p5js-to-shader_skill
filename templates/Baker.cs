// ベイカーのひな形。<NAME> を実際の名前に置換して使う。
// 実装済みの例: Assets/dennokoworks/Shader_test/Biometory/Editor/BiometoryBaker.cs
//
// 手順: 1パス目で描画範囲を実測 → 2パス目でカウンティングソートしながらテクセルへ書き込む。
// 詳細は references/02-bake-tables.md / 03-grid-partition.md を参照。

#if UNITY_EDITOR
using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace dennokoworks
{
    public static class <NAME>Baker
    {
        // --- ベイク設定 ---------------------------------------------------
        const int   TexSize    = 2048;   // 2のべき乗であること（シフト演算に落とすため）
        const int   PhaseCount = 320;    // 全体周期 / 1フレームあたりの t の増分（01-periodicity.md）
        const int   PointCount = 10000;  // 元スケッチのループ回数。65535 以下であること（16bit開始位置）
        const float CellSize   = 3.0f;   // 点の半径上限は この半分
        const float Margin     = 2.0f;   // 描画範囲の余白。半径より大きく取る

        const string RootDir      = "Assets/.../<NAME>";
        const string ShaderName   = "dennokoworks/<NAME>";
        const string PointTexPath = RootDir + "/Textures/<NAME>_PointTable.asset";
        const string CellTexPath  = RootDir + "/Textures/<NAME>_CellTable.asset";
        const string MaterialPath = RootDir + "/Materials/<NAME>.mat";

        [MenuItem("dennokoworks/<NAME>/Bake Tables")]
        public static void Bake()
        {
            try { BakeInternal(); }
            finally { EditorUtility.ClearProgressBar(); }
        }

        /// <summary>
        /// 元スケッチ 1 フレーム分の点座標を評価する。
        /// ★ 丸め差を避けるため必ず double で計算する（float だと周期の端で座標がずれる）。
        /// </summary>
        static void EvaluatePhase(int phase, Vector2[] dst)
        {
            double t = phase * Math.PI / 80.0;   // ← 元スケッチの t の刻み

            for (int idx = 0; idx < PointCount; idx++)
            {
                double i = idx;
                // --- ここに展開した数式を書く（01-periodicity.md の「スケッチをほどく」）---
                // double y = i / 235.0;
                // double k = (4.0 + Math.Cos(i / 9.0 - t * 2.0)) * Math.Cos(i / 35.0);
                // ...
                // dst[idx] = new Vector2((float)x, (float)y_out);
            }
        }

        static void BakeInternal()
        {
            var points = new Vector2[PointCount];

            // --- 1パス目: 描画範囲(AABB)を実測する。数式から推定しないこと ----
            float minX = float.MaxValue, minY = float.MaxValue;
            float maxX = float.MinValue, maxY = float.MinValue;

            for (int phase = 0; phase < PhaseCount; phase++)
            {
                if (Report("<NAME>: 描画範囲を計測中", (float)phase / PhaseCount)) return;
                EvaluatePhase(phase, points);
                for (int n = 0; n < PointCount; n++)
                {
                    var q = points[n];
                    if (q.x < minX) minX = q.x;
                    if (q.x > maxX) maxX = q.x;
                    if (q.y < minY) minY = q.y;
                    if (q.y > maxY) maxY = q.y;
                }
            }

            // 範囲をセル単位に切り上げ、グリッドと領域の端をぴったり合わせる
            float originX = minX - Margin;
            float originY = minY - Margin;
            int   gridX   = Mathf.CeilToInt((maxX + Margin - originX) / CellSize);
            int   gridY   = Mathf.CeilToInt((maxY + Margin - originY) / CellSize);
            float regionW = gridX * CellSize;
            float regionH = gridY * CellSize;

            int  cellCount   = gridX * gridY;
            long cellTexels  = (long)PhaseCount * cellCount;
            long pointTexels = (long)PhaseCount * PointCount;
            long capacity    = (long)TexSize * TexSize;

            // 容量オーバーは Error で止める（壊れたテーブルを出荷しない）
            if (cellTexels > capacity || pointTexels > capacity)
            {
                Debug.LogError($"[<NAME>] テーブルが {TexSize}x{TexSize} に収まりません。" +
                               $"セル表 {cellTexels} / 点表 {pointTexels} > {capacity}。" +
                               $"CellSize を大きくするか PhaseCount を減らしてください。");
                return;
            }

            // --- 2パス目: カウンティングソートしながらテクセルへ書き込む ------
            var pointBytes = new byte[capacity * 4];
            var cellBytes  = new byte[capacity * 4];

            var counts  = new int[cellCount];
            var starts  = new int[cellCount];
            var cursors = new int[cellCount];
            var cellOf  = new int[PointCount];

            int   maxInCell  = 0;
            int   overflowed = 0;
            float invCell    = 1f / CellSize;

            for (int phase = 0; phase < PhaseCount; phase++)
            {
                if (Report("<NAME>: テーブルを生成中", (float)phase / PhaseCount)) return;

                EvaluatePhase(phase, points);
                Array.Clear(counts, 0, cellCount);

                // 各点の所属セルを数える。Clamp は必須（浮動小数誤差で範囲外に落ちると点が消える）
                for (int n = 0; n < PointCount; n++)
                {
                    int cx = Mathf.Clamp((int)((points[n].x - originX) * invCell), 0, gridX - 1);
                    int cy = Mathf.Clamp((int)((points[n].y - originY) * invCell), 0, gridY - 1);
                    int c  = cy * gridX + cx;
                    cellOf[n] = c;
                    counts[c]++;
                }

                // 累積和で開始位置を確定
                int running = 0;
                for (int c = 0; c < cellCount; c++)
                {
                    starts[c] = cursors[c] = running;
                    running += counts[c];
                }

                // 点座標を並べ替えて書き込む（16bit固定小数、下位バイト→上位バイト）
                int pointBase = phase * PointCount;
                for (int n = 0; n < PointCount; n++)
                {
                    int slot = cursors[cellOf[n]]++;
                    int o    = (pointBase + slot) * 4;

                    ushort ux = ToFixed16((points[n].x - originX) / regionW);
                    ushort uy = ToFixed16((points[n].y - originY) / regionH);
                    pointBytes[o + 0] = (byte)(ux & 0xFF);
                    pointBytes[o + 1] = (byte)(ux >> 8);
                    pointBytes[o + 2] = (byte)(uy & 0xFF);
                    pointBytes[o + 3] = (byte)(uy >> 8);
                }

                // 索引を書き込む。開始位置は「フレーム先頭からの相対」（16bitに収めるため）
                int cellBase = phase * cellCount;
                for (int c = 0; c < cellCount; c++)
                {
                    int cnt = counts[c];
                    if (cnt > maxInCell) maxInCell = cnt;
                    if (cnt > 255) { overflowed++; cnt = 255; }

                    int o = (cellBase + c) * 4;
                    cellBytes[o + 0] = (byte)(starts[c] & 0xFF);
                    cellBytes[o + 1] = (byte)(starts[c] >> 8);
                    cellBytes[o + 2] = (byte)cnt;
                    cellBytes[o + 3] = 255;
                }
            }

            // 255点オーバーは Warning で継続（見た目の劣化は僅か）
            if (overflowed > 0)
            {
                Debug.LogWarning($"[<NAME>] 1セルに256点以上入った箇所が {overflowed} 件あり、" +
                                 $"255点で打ち切りました（最大 {maxInCell} 点）。");
            }

            // --- アセット化 ---------------------------------------------------
            var pointTex = WriteTexture(PointTexPath, pointBytes);
            var cellTex  = WriteTexture(CellTexPath,  cellBytes);

            var material = LoadOrCreateMaterial();
            if (material != null)
            {
                material.SetTexture("_PointTex", pointTex);
                material.SetTexture("_CellTex",  cellTex);
                material.SetVector("_Region", new Vector4(originX, originY, regionW, regionH));
                material.SetVector("_Grid",   new Vector4(gridX, gridY, CellSize, invCell)); // 逆数はCPU側で
                material.SetVector("_Bake",   new Vector4(PhaseCount, PointCount, 0, 0));
                EditorUtility.SetDirty(material);
            }

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            // 自己診断ログ（05-verification.md）
            Debug.Log($"[<NAME>] ベイク完了: {PhaseCount} フレーム x {PointCount} 点\n" +
                      $"  描画範囲 origin=({originX:F3}, {originY:F3}) size=({regionW}, {regionH})\n" +
                      $"  グリッド {gridX}x{gridY} (セル {CellSize}) / 1セル最大 {maxInCell} 点\n" +
                      $"  テクセル使用率 点表 {100.0 * pointTexels / capacity:F1}% / セル表 {100.0 * cellTexels / capacity:F1}%");
        }

        static ushort ToFixed16(float normalized)
            => (ushort)Mathf.Clamp(Mathf.RoundToInt(normalized * 65535f), 0, 65535);

        /// <summary>
        /// RGBA32 の生データを Texture2D アセットとして保存する。
        /// TextureImporter を経由しない .asset なので sRGB 変換も圧縮もかからず、
        /// Point フィルタ設定がそのまま保持される（値の完全性が必須なため）。
        /// </summary>
        static Texture2D WriteTexture(string path, byte[] raw)
        {
            EnsureDirectory(path);

            var tex = new Texture2D(TexSize, TexSize, TextureFormat.RGBA32, false, /*linear:*/ true)
            {
                filterMode = FilterMode.Point,
                wrapMode   = TextureWrapMode.Clamp,
                anisoLevel = 0,
            };
            tex.LoadRawTextureData(raw);
            tex.Apply(false, false); // readable のまま保持しないとアセットにデータが載らない

            var existing = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            if (existing != null)
            {
                // 参照を保ったまま中身だけ差し替える（再ベイクでマテリアル参照が切れないように）
                EditorUtility.CopySerialized(tex, existing);
                UnityEngine.Object.DestroyImmediate(tex);
                EditorUtility.SetDirty(existing);
                return existing;
            }

            tex.name = Path.GetFileNameWithoutExtension(path);
            AssetDatabase.CreateAsset(tex, path);
            return tex;
        }

        static Material LoadOrCreateMaterial()
        {
            var existing = AssetDatabase.LoadAssetAtPath<Material>(MaterialPath);
            if (existing != null) return existing;

            var shader = Shader.Find(ShaderName);
            if (shader == null)
            {
                Debug.LogError($"[<NAME>] シェーダー \"{ShaderName}\" が見つかりません。");
                return null;
            }

            EnsureDirectory(MaterialPath);
            var material = new Material(shader) { name = "<NAME>" };
            AssetDatabase.CreateAsset(material, MaterialPath);
            return material;
        }

        static void EnsureDirectory(string assetPath)
        {
            string dir = Path.GetDirectoryName(assetPath).Replace('\\', '/');
            if (AssetDatabase.IsValidFolder(dir)) return;

            string[] parts = dir.Split('/');
            string cur = parts[0];
            for (int n = 1; n < parts.Length; n++)
            {
                string next = cur + "/" + parts[n];
                if (!AssetDatabase.IsValidFolder(next))
                    AssetDatabase.CreateFolder(cur, parts[n]);
                cur = next;
            }
        }

        static bool Report(string title, float progress)
            => EditorUtility.DisplayCancelableProgressBar(title, $"{progress * 100f:F0}%", progress);
    }
}
#endif

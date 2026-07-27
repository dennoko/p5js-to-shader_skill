# 02. LUT テクスチャの設計とベイク

周期が有限だと分かったら、全フレーム × 全点の座標をテクスチャに焼く。
これでフラグメントシェーダーから**数式の評価が完全に消える**。

---

## 1. 2 枚構成の役割分担

| テクスチャ | 内容 | インデックス |
|---|---|---|
| `_PointTex` | 点の座標。**セル順に並べ替え済み** | `phase * PointCount + セル内通し番号` |
| `_CellTex` | グリッドの索引（開始位置と点数） | `phase * (GX*GY) + cy*GX + cx` |

「並べ替え済み」がこの設計の要。点をセル単位で連続配置しておくことで、
シェーダー側は `_CellTex` から `(head, count)` を 1 回引くだけで、
そのセルの点を `_PointTex` の連続領域から順に読める。

---

## 2. 1 次元インデックス → 2D テクセル

テーブルは論理的に 1 次元配列だが、テクスチャは 2D。
**辺長を 2 のべき乗にすると、除算・剰余がシフトとマスクに落ちる。**

```hlsl
#define TEX_W     2048u
#define TEX_SHIFT 11u              // log2(2048)
#define TEX_MASK  2047u            // 2048 - 1
#define TEX_INV   0.00048828125    // 1/2048

float4 FetchIndexed(sampler2D tex, uint idx)
{
    float x = (float)(idx &  TEX_MASK);   // idx % 2048
    float y = (float)(idx >> TEX_SHIFT);  // idx / 2048
    return tex2Dlod(tex, float4((x + 0.5) * TEX_INV, (y + 0.5) * TEX_INV, 0, 0));
}
```

**ポイント**
- `+ 0.5` はテクセル中心を指すため。これを忘れると隣のテクセルを引くことがある
- `tex2Dlod` を使う（`tex2D` はループ内で微分が取れず未定義動作になる）
- 2048² = 4,194,304 テクセルが容量上限

---

## 3. 16bit 固定小数エンコード

RGBA32 の 1ch は 8bit しかないので、座標には精度が足りない。
**2ch を使って 16bit 固定小数にする。**

### 書き込み側（C#）

```csharp
static ushort ToFixed16(float normalized)   // normalized は [0,1]
{
    return (ushort)Mathf.Clamp(Mathf.RoundToInt(normalized * 65535f), 0, 65535);
}

ushort ux = ToFixed16((p.x - originX) / regionW);   // 描画範囲で正規化
ushort uy = ToFixed16((p.y - originY) / regionH);
bytes[o+0] = (byte)(ux & 0xFF);   // R = 下位バイト
bytes[o+1] = (byte)(ux >> 8);     // G = 上位バイト
bytes[o+2] = (byte)(uy & 0xFF);   // B
bytes[o+3] = (byte)(uy >> 8);     // A
```

### 読み出し側（HLSL）

```hlsl
// x = 下位バイト, y = 上位バイト → [0,1]
float Decode16(float2 loHi)
{
    return dot(loHi, float2(255.0, 65280.0) / 65535.0);
}
```

導出: 下位バイト値 `v`（サンプル値は `v/255`）→ `v/255 * 255/65535 = v/65535` ✓
上位バイト値 `h`（サンプル値は `h/255`）→ `h/255 * 65280/65535 = h*256/65535` ✓

**`dot` 1 命令で復号できる形にしておく**のが要点（ループ内で毎回呼ばれるため）。

### 精度

描画範囲を 16bit で分割するので、精度は `範囲 / 65535`。
Biometory: X 方向 228/65535 ≈ **0.0035 単位** / Y 方向 339/65535 ≈ **0.0052 単位**。
点の半径 1.5 に対して十分細かい。

**正規化の基準を「画面全体」ではなく「実測した描画範囲」にする**ことで精度を稼いでいる。

---

## 4. 描画範囲（Region）は実測する

数式から AABB を推定しない。**全フレームを 1 パス走査して min/max を取る。**

```csharp
// 1パス目: 範囲計測
for (int phase = 0; phase < PhaseCount; phase++) {
    EvaluatePhase(phase, points);
    foreach (var q in points) { minX = Min(minX, q.x); /* ... */ }
}

// 余白を足し、セル単位に切り上げてグリッドと領域の端を揃える
float originX = minX - Margin;
float originY = minY - Margin;
int   gridX   = CeilToInt((maxX + Margin - originX) / CellSize);
int   gridY   = CeilToInt((maxY + Margin - originY) / CellSize);
float regionW = gridX * CellSize;      // ← セルの整数倍になる
float regionH = gridY * CellSize;
```

**`regionW = gridX * CellSize` にするのが重要。**
領域幅とグリッドがぴったり一致するので、シェーダー側の格子座標計算に
端数処理が要らなくなる。

Margin は点の半径より大きく取る（Biometory は 2.0、半径上限 1.5）。

---

## 5. 容量チェック

```
必要テクセル数:
  _PointTex : PhaseCount * PointCount
  _CellTex  : PhaseCount * GridX * GridY
容量: 2048 * 2048 = 4,194,304
```

Biometory 実績:

| | 計算 | テクセル | 使用率 |
|---|---|---|---|
| `_PointTex` | 320 × 10000 | 3,200,000 | 76.3% |
| `_CellTex` | 320 × (76×113) | 2,748,160 | 65.5% |

**溢れたときの調整順序**（効果の大きい順）:
1. `CellSize` を上げる → セル数が二乗で減る（`_CellTex` に効く）
2. `PointCount` を間引く → 両方に効くが見た目が変わる
3. `PhaseCount` を減らす → 両方に効くがカクつく

---

## 6. 16bit 開始位置の制約

`_CellTex` の R,G に入れる開始位置は**フレーム先頭からの相対値**。
絶対インデックス（`phase * PointCount + slot`）を入れると 16bit を超える。

```
制約: PointCount ≤ 65535
```

シェーダー側で `pointBase = phase * PointCount` を足し戻す。

点数が 65535 を超える場合は、開始位置を 24bit（3ch）にするか、
セルサイズを大きくして「開始位置ではなくセルインデックス自体を圧縮する」方式に変える。

---

## 7. Unity での保存 — PNG ではなく .asset

**これは値の完全性のために必須。**

```csharp
var tex = new Texture2D(TexSize, TexSize, TextureFormat.RGBA32, false, /*linear:*/ true)
{
    filterMode = FilterMode.Point,     // 補間禁止（値そのものなので）
    wrapMode   = TextureWrapMode.Clamp,
    anisoLevel = 0,
};
tex.LoadRawTextureData(raw);
tex.Apply(false, /*makeNoLongerReadable:*/ false);   // false のままでないと .asset にデータが載らない
AssetDatabase.CreateAsset(tex, path);   // ← .asset
```

| 保存形式 | 問題 |
|---|---|
| PNG + TextureImporter | sRGB 変換で値が歪む。圧縮（DXT）で完全に壊れる。設定が人手で崩される |
| **`.asset` (Texture2D)** | インポーターを通らないので、上記が一切起きない ✓ |

**`new Texture2D(..., linear: true)`** の第 4 引数（linear）を忘れると sRGB 扱いになる。

### 再ベイク時に参照を保つ

新しくアセットを作り直すとマテリアルの参照が切れる。中身だけ差し替える:

```csharp
var existing = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
if (existing != null) {
    EditorUtility.CopySerialized(tex, existing);
    Object.DestroyImmediate(tex);
    EditorUtility.SetDirty(existing);
    return existing;
}
```

---

## 8. レイアウト定数はベイカーがマテリアルへ書き込む

シェーダー側は `[HideInInspector]` で受け取る。人が触ると即破綻するため。

```csharp
material.SetVector("_Region", new Vector4(originX, originY, regionW, regionH));
material.SetVector("_Grid",   new Vector4(gridX, gridY, CellSize, 1f/CellSize));
material.SetVector("_Bake",   new Vector4(PhaseCount, PointCount, 0, 0));
```

**`1/CellSize` を CPU 側で入れておく**のがささやかだが効く（フラグメントで毎回除算しない）。

---

## 9. 未ベイク時のフォールバック

テクスチャ未設定時、Unity は `"black"` を返す。
`_CellTex` が全ゼロ = **全セル count 0** となり、ループが 1 回も回らず背景色だけが描かれる。

```hlsl
[NoScaleOffset] _CellTex ("Cell Table (baked)", 2D) = "black" {}
```

**エラーにも真っ黒にもならず、正しく「何も描かれない」状態になる**設計。
`"white"` にすると count = 255 になって暴走するので必ず `"black"`。

---

## 次に読む

→ [03-grid-partition.md](03-grid-partition.md)

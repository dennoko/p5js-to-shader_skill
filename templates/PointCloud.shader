// 点群 LUT シェーダーのひな形。<NAME> を実際の名前に置換して使う。
// 実装済みの例: Assets/dennokoworks/Shader_test/Biometory/Shaders/Biometory.shader
//
// 前提: templates/Baker.cs でベイクした _PointTex / _CellTex を読む。
// 詳細は references/04-fragment-runtime.md を参照。

Shader "dennokoworks/<NAME>"
{
    Properties
    {
        // 未ベイク時は "black" = 全セル count 0 として扱われ、背景色だけが描かれる。
        // "white" にすると count = 255 になって暴走するので必ず "black"。
        [NoScaleOffset] _PointTex ("Point Table (baked)", 2D) = "black" {}
        [NoScaleOffset] _CellTex  ("Cell Table (baked)",  2D) = "black" {}

        [Header(Appearance)]
        [HDR] _Color ("Point Color", Color)      = (1, 1, 1, 1)
        _BackColor   ("Background Color", Color) = (0.0353, 0.0353, 0.0353, 0)
        // 上限はグリッドのセルサイズの半分（2x2 探索が成立する条件）
        _PointSize   ("Point Size", Range(0.05, 1.5)) = 0.9
        _PointAlpha  ("Point Alpha", Range(0, 1)) = 0.376   // 元コードの stroke(w, 96) = 96/255

        [Header(Placement)]
        _AreaOffset ("Area Offset (UV)", Vector) = (0, 0, 0, 0)
        _AreaScale  ("Area Scale (UV)",  Vector) = (1, 1, 0, 0)
        [ToggleUI] _FlipY ("Flip Y (match p5 canvas)", Float) = 1

        [Header(Animation)]
        _Speed      ("Loop Speed", Range(0, 4)) = 1
        // 実行時の品質ノブ。再ベイクなしで負荷を下げられる（密集部が薄くなる）
        _MaxPerCell ("Max Points Per Cell", Range(1, 255)) = 255

        [Header(Rendering)]
        [Enum(UnityEngine.Rendering.BlendMode)] _SrcBlend ("Src Blend", Float) = 5  // SrcAlpha
        [Enum(UnityEngine.Rendering.BlendMode)] _DstBlend ("Dst Blend", Float) = 10 // OneMinusSrcAlpha
        [Enum(UnityEngine.Rendering.CullMode)]  _Cull     ("Cull", Float) = 2       // Back

        // --- 以下はベイク時に Baker が書き込むレイアウト定数（手で触らないこと） ---
        [HideInInspector] _Region ("Region (x0,y0,w,h)",       Vector) = (0, 0, 1, 1)
        [HideInInspector] _Grid   ("Grid (gx,gy,cell,1/cell)", Vector) = (1, 1, 3, 0.3333333)
        [HideInInspector] _Bake   ("Bake (phases,points,0,0)", Vector) = (1, 1, 0, 0)
    }

    SubShader
    {
        Tags
        {
            "Queue"           = "Transparent"
            "RenderType"      = "Transparent"
            "IgnoreProjector" = "True"
            "PreviewType"     = "Plane"
        }

        Blend [_SrcBlend] [_DstBlend]
        ZWrite Off
        Cull [_Cull]

        Pass
        {
            Name "<NAME>"

            CGPROGRAM
            #pragma vertex   vert
            #pragma fragment frag
            #pragma target   3.5              // uint 演算 / tex2Dlod に必要
            #pragma multi_compile_instancing
            #include "UnityCG.cginc"

            // ベイクテクスチャは 2048x2048 固定。除算/剰余をシフトに落とすため定数化。
            #define TEX_W     2048u
            #define TEX_SHIFT 11u
            #define TEX_MASK  2047u
            #define TEX_INV   0.00048828125   // 1/2048

            sampler2D _PointTex;
            sampler2D _CellTex;

            float4 _Color, _BackColor;
            float  _PointSize, _PointAlpha;
            float4 _AreaOffset, _AreaScale;
            float  _FlipY, _Speed, _MaxPerCell;
            float4 _Region, _Grid, _Bake;

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv     : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv  : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            v2f vert(appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(v2f, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv  = v.uv;
                return o;
            }

            // 1次元インデックスで 2048x2048 テクスチャを引く（Point フィルタ前提）
            float4 FetchIndexed(sampler2D tex, uint idx)
            {
                float x = (float)(idx &  TEX_MASK);
                float y = (float)(idx >> TEX_SHIFT);
                return tex2Dlod(tex, float4((x + 0.5) * TEX_INV, (y + 0.5) * TEX_INV, 0, 0));
            }

            // 8bit x 2ch に分割された 16bit 固定小数を [0,1] へ復号（x=下位, y=上位）
            float Decode16(float2 loHi)
            {
                return dot(loHi, float2(255.0, 65280.0) / 65535.0);
            }

            float4 frag(v2f i) : SV_Target
            {
                // --- 1. UV → 描画エリアのローカル座標 ---
                float2 st = (i.uv - _AreaOffset.xy) / _AreaScale.xy;

                // p5 のキャンバスは Y 下向き。_FlipY は uniform なので分岐しても安全
                if (_FlipY > 0.5) st.y = 1.0 - st.y;

                float2 p = _Region.xy + st * _Region.zw;   // 仮想キャンバス座標

                // ★ 微分は 2x2 クアッド単位で評価されるため、分岐の「前」に取る。
                //    ループやアーリーアウトの中で呼ぶとエリア境界で値が壊れる。
                float aa = max(max(fwidth(p.x), fwidth(p.y)), 1e-5);

                // --- 2. アーリーアウト: エリア外はループを1回も回さない ---
                if (any(saturate(st) != st)) return _BackColor;

                // --- 3. 現在の位相。_Bake.x フレームで完全に一周する ---
                float phaseCount = _Bake.x;
                float loopSec    = phaseCount / 60.0;      // 元コードの 60fps 換算での1周時間
                float phaseF     = frac(_Time.y * _Speed / loopSec) * phaseCount;
                uint  phase      = (uint)min(floor(phaseF), phaseCount - 1.0);

                uint gx        = (uint)_Grid.x;
                uint gy        = (uint)_Grid.y;
                uint cellBase  = phase * gx * gy;
                uint pointBase = phase * (uint)_Bake.y;

                // --- 4. グリッド探索。半径 ≤ セルサイズ/2 なら 2x2 セルで漏れなく列挙できる ---
                float  R  = min(_PointSize, _Grid.z * 0.5);
                float2 gf = (p - _Region.xy) * _Grid.w - 0.5;   // 半セルずらした格子座標
                int2   c0 = (int2)floor(gf);

                // 元コードは半透明の点を重ね塗りしているので、min ではなく透過率の積で再現する
                float trans = 1.0;

                [unroll]
                for (int oy = 0; oy < 2; ++oy)
                {
                    [unroll]
                    for (int ox = 0; ox < 2; ++ox)
                    {
                        int2 c = c0 + int2(ox, oy);
                        if (c.x < 0 || c.y < 0 || c.x >= (int)gx || c.y >= (int)gy) continue;

                        float4 cd    = FetchIndexed(_CellTex, cellBase + (uint)c.y * gx + (uint)c.x);
                        uint   head  = pointBase + (uint)(Decode16(cd.rg) * 65535.0 + 0.5);
                        uint   count = (uint)min(cd.b * 255.0 + 0.5, _MaxPerCell);

                        // ★ [loop] を省くとコンパイラが unroll を試みてコンパイルが爆発する
                        [loop]
                        for (uint n = 0; n < count; ++n)
                        {
                            float4 pd = FetchIndexed(_PointTex, head + n);
                            float2 q  = _Region.xy + float2(Decode16(pd.rg), Decode16(pd.ba)) * _Region.zw;

                            float dist = length(p - q);
                            // 縮小時は aa が広がってフェード幅が半径を上回り、自然に減光する
                            float a    = _PointAlpha * smoothstep(R, R - max(aa, R * 0.35), dist);
                            trans *= 1.0 - a;
                        }
                    }
                }

                float coverage = 1.0 - trans;
                return lerp(_BackColor, _Color, coverage);
            }
            ENDCG
        }
    }

    Fallback Off
}

// Upgrade NOTE: replaced 'mul(UNITY_MATRIX_MVP,*)' with 'UnityObjectToClipPos(*)'
// Restored from git 8cf593a8 (SCANsat Shaders source dump). This is the shader
// SCAN_UI_Loader.loadShaders() looks up by name ("Hidden/EdgeDetectColors") and
// SCANEdgeDetect drives (_RampTex). Its source was
// missing from the Unity project, so rebuilding scan_shaders.scan dropped it; restored
// here so the rebuilt bundle keeps the anomaly-camera edge-detect effect.

Shader "Hidden/EdgeDetectColors" {
	Properties {
		_MainTex ("Base (RGB)", 2D) = "" {}
		_RampTex ("Ramp", 2D) = "grayscaleRamp" {}
	}

	Subshader {
		Pass {
			ZTest Always Cull Off ZWrite Off
			Fog { Mode off }

			CGPROGRAM
			#pragma vertex vert
			#pragma fragment frag
			#include "UnityCG.cginc"

	struct v2f {
		float4 pos : SV_POSITION;
		float2 uv[5] : TEXCOORD0;
	};

	sampler2D _MainTex;
	uniform float4 _MainTex_TexelSize;

	sampler2D _CameraDepthNormalsTexture;   // bound by SCANEdgeDetect's DepthNormals camera flag
	// Properties alone do not declare the identifier in HLSL: 10015ddc dropped this line and the
	// shader stopped compiling, so frag's tex2D(_RampTex, remap) had nothing to bind.
	sampler2D _RampTex;

	// The anomaly camera never tuned these, so they are hard-coded (they were material properties
	// once; setting them did nothing). Sample distance scales the vertex offsets; the two weights
	// scale the normal and depth differences CheckSame compares against its thresholds.
	static const half SAMPLE_DISTANCE = 0.75;
	static const half NORMAL_WEIGHT = 0.75;
	static const half DEPTH_WEIGHT = 0.75;

	inline half CheckSame(half2 centerNormal, float centerDepth, half4 theSample)
	{
		// difference in normals - no need to decode them here
		half2 diff = abs(centerNormal - theSample.xy) * NORMAL_WEIGHT;
		half isSameNormal = (diff.x + diff.y) * NORMAL_WEIGHT < 0.1;

		// difference in depth, threshold scaled by the distance
		float sampleDepth = DecodeFloatRG(theSample.zw);
		float zdiff = abs(centerDepth - sampleDepth);
		half isSameDepth = zdiff * DEPTH_WEIGHT < 0.09 * centerDepth;

		// 1 if normals and depth are similar enough, 0 otherwise
		return isSameNormal * isSameDepth;
	}

	v2f vert(appdata_img v)
	{
		v2f o;
		o.pos = UnityObjectToClipPos(v.vertex);

		float2 uv = v.texcoord.xy;
		o.uv[0] = uv;
	#if UNITY_UV_STARTS_AT_TOP
		if (_MainTex_TexelSize.y < 0)
			uv.y = 1 - uv.y;   // the depth-normals texture is flipped on this API
	#endif

		// diagonal neighbours at SAMPLE_DISTANCE texels
		o.uv[1] = uv + _MainTex_TexelSize.xy * half2(1, 1) * SAMPLE_DISTANCE;
		o.uv[2] = uv + _MainTex_TexelSize.xy * half2(-1, -1) * SAMPLE_DISTANCE;
		o.uv[3] = uv + _MainTex_TexelSize.xy * half2(-1, 1) * SAMPLE_DISTANCE;
		o.uv[4] = uv + _MainTex_TexelSize.xy * half2(1, -1) * SAMPLE_DISTANCE;
		return o;
	}

	half4 frag(v2f i) : SV_Target {
		half4 sample1 = tex2D(_CameraDepthNormalsTexture, i.uv[1].xy);
		half4 sample2 = tex2D(_CameraDepthNormalsTexture, i.uv[2].xy);
		half4 sample3 = tex2D(_CameraDepthNormalsTexture, i.uv[3].xy);
		half4 sample4 = tex2D(_CameraDepthNormalsTexture, i.uv[4].xy);

		half edge = 1.0;
		edge *= CheckSame(sample1.xy, DecodeFloatRG(sample1.zw), sample2);
		edge *= CheckSame(sample3.xy, DecodeFloatRG(sample3.zw), sample4);

		half4 col = half4(0, 0, 0, 1);
		if (edge > 0)
			col = tex2D(_MainTex, i.uv[0].xy);

		// everything dark becomes dark amber; the originally-dark lines stay bright amber
		fixed grayscale = Luminance(col.rgb);
		half2 remap = half2(grayscale, .5);
		fixed4 output = tex2D(_RampTex, remap);
		output.a = col.a;
		return output;
	}

			ENDCG
		}
	}

	Fallback off
}

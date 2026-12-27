using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace AvatarGuard.Editor.Upload
{
    /// <summary>
    /// Writes the per-avatar animator key into the FX controller.
    ///
    /// Design:
    ///   - Creates (or reuses) a layer named "AvatarGuard_Key" with a single
    ///     state whose Material Property Block drives the shader property
    ///     `_AG_ANIM_KEY` to the baked key value from the server.
    ///   - The key value rides as four float parameters packed into a Vector4.
    ///   - Why animator (vs just a material property): animator-driven values
    ///     propagate via VRChat's replication, and more importantly, a static
    ///     simulator must replay the animator state machine to reproduce the
    ///     value. If they don't, the vertex-pass final XOR trashes the output.
    ///
    /// Uses SendMessage (parameter drivers via VRC_AvatarParameterDriver in
    /// real VRChat projects) is OUT OF SCOPE here because it requires
    /// VRCSDK3 types we don't want to hard-depend on. For an initial build we
    /// write the key as a one-shot animation clip + state that sets the
    /// material vector; VRChat replicates animator state so other viewers see
    /// the same value.
    /// </summary>
    public static class AnimatorKeyBinder
    {
        public const string LAYER_NAME = "AvatarGuard_Key";
        public const string PHASE_LAYER_NAME = "AvatarGuard_Phase";
        /// <summary>Frames per phase step. 1/60s per step => a N=4 cycle spans ~66ms,
        /// well below any perceptual threshold for mesh wobble.</summary>
        private const float PHASE_STEP_SECONDS = 1f / 60f;

        public static void EnsureKeyLayer(AnimatorController fx, UploadService.ProtectResponse r,
            IList<Renderer> renderers = null, Transform avatarRoot = null)
        {
            // Remove any existing layer so repeated uploads don't accumulate.
            for (int i = fx.layers.Length - 1; i >= 0; i--)
            {
                if (fx.layers[i].name == LAYER_NAME) fx.RemoveLayer(i);
            }

            var layer = new AnimatorControllerLayer
            {
                name = LAYER_NAME,
                defaultWeight = 1,
                stateMachine = new AnimatorStateMachine
                {
                    name = LAYER_NAME + "_sm",
                    hideFlags = HideFlags.HideInHierarchy,
                },
            };
            AssetDatabase.AddObjectToAsset(layer.stateMachine, fx);

            // Create a key-driving animation clip.
            var clip = new AnimationClip { name = LAYER_NAME + "_clip", legacy = false };
            float[] vals = new float[4]
            {
                BitConverter.Int32BitsToSingle((int)r.animKey[0]),
                BitConverter.Int32BitsToSingle((int)r.animKey[1]),
                BitConverter.Int32BitsToSingle((int)r.animKey[2]),
                BitConverter.Int32BitsToSingle((int)r.animKey[3]),
            };
            string[] comps = { ".x", ".y", ".z", ".w" };
            // Bind each avatar renderer at its real transform path under the animator root.
            var targets = new List<(string path, Type type)>();
            if (renderers != null)
            {
                foreach (var rend in renderers)
                {
                    if (rend == null) continue;
                    string path = avatarRoot != null ? AnimationUtility.CalculateTransformPath(rend.transform, avatarRoot) : rend.name;
                    var keyT = (path, rend.GetType());
                    if (!targets.Contains(keyT)) targets.Add(keyT);
                }
            }
            if (targets.Count == 0) targets.Add(("", typeof(Renderer)));
            foreach (var (path, type) in targets)
            {
                for (int i = 0; i < 4; i++)
                {
                    var curve = new AnimationCurve(new Keyframe(0, vals[i]), new Keyframe(1f / 60f, vals[i]));
                    var binding = new EditorCurveBinding
                    {
                        path = path,
                        type = type,
                        propertyName = "material." + r.animKeyPropertyName + comps[i],
                    };
                    AnimationUtility.SetEditorCurve(clip, binding, curve);
                }
            }
            AssetDatabase.AddObjectToAsset(clip, fx);

            var state = layer.stateMachine.AddState(LAYER_NAME + "_state");
            state.motion = clip;
            state.writeDefaultValues = false;
            layer.stateMachine.defaultState = state;

            fx.AddLayer(layer);

            // Phased-reconstruction layer: cycles _AG_PHASE.x through 0..count-1
            // with constant-tangent keyframes so each step is a discrete integer
            // value, not an interpolation. Looping. Every vertex is "active"
            // (exact position) once per cycle; RenderDoc single-frame captures
            // thus only ever see 1/count of the mesh at exact positions.
            if (r.phase != null && r.phase.count > 1 && !string.IsNullOrEmpty(r.phase.propertyName))
            {
                AddPhaseLayer(fx, r.phase, targets);
            }

            EditorUtility.SetDirty(fx);
        }

        private static void AddPhaseLayer(AnimatorController fx, UploadService.PhaseInfo phase, List<(string path, Type type)> targets)
        {
            var layer = new AnimatorControllerLayer
            {
                name = PHASE_LAYER_NAME,
                defaultWeight = 1,
                stateMachine = new AnimatorStateMachine
                {
                    name = PHASE_LAYER_NAME + "_sm",
                    hideFlags = HideFlags.HideInHierarchy,
                },
            };
            AssetDatabase.AddObjectToAsset(layer.stateMachine, fx);

            var clip = new AnimationClip { name = PHASE_LAYER_NAME + "_clip", legacy = false };
            // Loop so the cycle repeats forever.
            AnimationClipSettings settings = AnimationUtility.GetAnimationClipSettings(clip);
            settings.loopTime = true;
            AnimationUtility.SetAnimationClipSettings(clip, settings);

            float cycleSeconds = PHASE_STEP_SECONDS * phase.count;
            // Build keyframes: at t = i*step, value = i. Constant-tangent so the
            // curve HOLDS each integer value through the step instead of ramping.
            foreach (var (path, type) in targets)
            {
                var keys = new Keyframe[phase.count];
                for (int i = 0; i < phase.count; i++)
                {
                    keys[i] = new Keyframe(i * PHASE_STEP_SECONDS, i);
                }
                var curve = new AnimationCurve(keys);
                for (int i = 0; i < phase.count; i++)
                {
                    AnimationUtility.SetKeyLeftTangentMode(curve, i, AnimationUtility.TangentMode.Constant);
                    AnimationUtility.SetKeyRightTangentMode(curve, i, AnimationUtility.TangentMode.Constant);
                }
                var binding = new EditorCurveBinding
                {
                    path = path,
                    type = type,
                    propertyName = "material." + phase.propertyName + ".x",
                };
                AnimationUtility.SetEditorCurve(clip, binding, curve);
            }
            AssetDatabase.AddObjectToAsset(clip, fx);

            var state = layer.stateMachine.AddState(PHASE_LAYER_NAME + "_state");
            state.motion = clip;
            state.writeDefaultValues = false;
            state.speed = 1;
            layer.stateMachine.defaultState = state;
            fx.AddLayer(layer);
        }
    }
}

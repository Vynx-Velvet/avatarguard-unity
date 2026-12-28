using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using VRC.SDKBase.Editor.BuildPipeline;

namespace AvatarGuard.Editor.Quest
{
    /// <summary>
    /// Ensures AvatarGuard's compiled shader variants are present in Android
    /// avatar builds so the Quest GPU can load them at avatar activation time.
    /// </summary>
    public class QuestShaderVariantRetention : IVRCSDKBuildRequestedCallback
    {
        public int callbackOrder => 100000;

        // Candidate type names scanned across loaded assemblies.
        private static readonly string[] StripperTypeNames = new[]
        {
            "StripAndroidAvatars",
            "VRC.SDKBase.Editor.ShaderStripping.StripAndroidAvatars",
            "VRC.SDK3.Editor.ShaderStripping.StripAndroidAvatars",
            "StripShadersAndroid",
            "VRC.SDKBase.Editor.StripShadersAndroid",
            "VRC.SDKBase.Editor.ShaderStripping.StripShadersAndroid",
            "AndroidAvatarShaderStripper",
            "VRC.SDKBase.Editor.ShaderStripping.AndroidAvatarShaderStripper",
            "StripMobileShaders",
            "VRC.SDKBase.Editor.ShaderStripping.StripMobileShaders",
        };

        // Candidate field names scanned on each matched type.
        private static readonly string[] BuildTypeFieldNames = new[]
        {
            "_buildType",
            "s_BuildType",
            "s_buildType",
            "buildType",
            "m_BuildType",
            "CurrentBuildType",
            "_currentBuildType",
        };

        public bool OnBuildRequested(VRCSDKRequestedBuildType requestedBuildType)
        {
            if (requestedBuildType != VRCSDKRequestedBuildType.Avatar) return true;

            var hitTypes = new HashSet<Type>();
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException ex) { types = ex.Types ?? Array.Empty<Type>(); }
                catch { continue; }

                foreach (var t in types)
                {
                    if (t == null) continue;
                    if (!IsCandidateStripperType(t)) continue;
                    if (!hitTypes.Add(t)) continue;

                    foreach (var fieldName in BuildTypeFieldNames)
                    {
                        FieldInfo f;
                        try { f = t.GetField(fieldName, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public); }
                        catch { continue; }
                        if (f == null) continue;
                        try
                        {
                            if (f.FieldType.IsValueType && Nullable.GetUnderlyingType(f.FieldType) == null)
                                f.SetValue(null, Activator.CreateInstance(f.FieldType));
                            else
                                f.SetValue(null, null);
                            Debug.Log("[AvatarGuard] Quest variant retention active.");
                        }
                        catch (Exception e)
                        {
                            Debug.LogWarning("[AvatarGuard] Quest variant retention could not configure state: " + e.Message);
                        }
                        break; // one field per type
                    }
                }
            }
            return true;
        }

        private static bool IsCandidateStripperType(Type t)
        {
            // Match by full name or simple name against the known list.
            foreach (var name in StripperTypeNames)
            {
                if (t.FullName == name) return true;
                if (t.Name == name) return true;
                // Also accept dotted names where the suffix matches (robust to assembly refactors).
                if (name.Contains('.') && t.FullName != null && t.FullName.EndsWith("." + name.Substring(name.LastIndexOf('.') + 1), StringComparison.Ordinal))
                    return true;
            }
            return false;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace DaveTheDiverCoop;

// A copied UI object keeps only what Unity saves with it. References the game
// fills in at run time stay empty (or still point at the original). For every
// script in the copy, fill each empty reference from the original, pointing it
// at the matching part of the copy when the original pointed inside itself.
internal static class CloneRepair
{
    private static bool IsNull(object o) => o == null || (o is UnityEngine.Object u && u == null);

    internal static int Fill(GameObject original, GameObject copy, string label)
    {
        var fixes = new List<string>();
        try
        {
            var a = original.GetComponentsInChildren<MonoBehaviour>(true);
            var b = copy.GetComponentsInChildren<MonoBehaviour>(true);
            if (a.Length != b.Length)
            {
                Plugin.Logger.LogWarning($"{label}: copy has {b.Length} scripts, original {a.Length}; not repairing");
                return 0;
            }
            for (var i = 0; i < a.Length; i++)
            {
                var from = a[i];
                var to = b[i];
                if (from == null || to == null)
                    continue;
                var type = from.GetType();
                if (type.Assembly != typeof(PlayerCharacter).Assembly)
                    continue;
                FillObject(type, from, to, original.transform, copy.transform, from.name, fixes);
            }
        }
        catch (Exception exception)
        {
            Plugin.Logger.LogWarning($"{label}: repair failed: {exception.Message}");
        }
        Plugin.Logger.LogInfo($"{label}: filled {fixes.Count} reference(s): {string.Join(", ", fixes)}");
        return fixes.Count;
    }

    private static void FillObject(Type type, object from, object to, Transform fromRoot, Transform toRoot, string where, List<string> fixes)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        for (var t = type; t != null && t.Assembly == typeof(PlayerCharacter).Assembly; t = t.BaseType)
        {
            foreach (var field in t.GetFields(flags))
            {
                if (field.IsInitOnly || field.FieldType.IsValueType || field.FieldType == typeof(string))
                    continue;
                if (!typeof(UnityEngine.Object).IsAssignableFrom(field.FieldType))
                    continue;
                object value, current;
                try
                {
                    value = field.GetValue(from);
                    current = field.GetValue(to);
                }
                catch
                {
                    continue;
                }
                if (IsNull(value))
                    continue;
                var mapped = Map(value, fromRoot, toRoot, field.FieldType);
                if (!IsNull(current))
                {
                    // Still pointing at the original's part? Point at the copy's.
                    if (current is Component c && c != null && c.transform.IsChildOf(fromRoot) && !IsNull(mapped))
                    {
                        Set(field, to, mapped);
                        fixes.Add($"{where}.{field.Name}(re-pointed)");
                    }
                    else if (current is GameObject g && g != null && g.transform.IsChildOf(fromRoot) && !IsNull(mapped))
                    {
                        Set(field, to, mapped);
                        fixes.Add($"{where}.{field.Name}(re-pointed)");
                    }
                    continue;
                }
                if (!IsNull(mapped))
                {
                    Set(field, to, mapped);
                    fixes.Add($"{where}.{field.Name}");
                }
                else if (value is UnityEngine.Object unityObject && unityObject != null &&
                         !(value is Component comp && comp.transform.IsChildOf(fromRoot)) &&
                         !(value is GameObject go && go.transform.IsChildOf(fromRoot)))
                {
                    // Something outside the panel (shared asset, camera...): share it.
                    Set(field, to, unityObject);
                    fixes.Add($"{where}.{field.Name}(shared)");
                }
            }
        }
    }

    private static object Map(object value, Transform fromRoot, Transform toRoot, Type fieldType)
    {
        Transform source = value switch
        {
            Component component when component != null => component.transform,
            GameObject gameObject when gameObject != null => gameObject.transform,
            _ => null,
        };
        if (source == null || !source.IsChildOf(fromRoot))
            return null;
        var path = Path(fromRoot, source);
        var target = path.Length == 0 ? toRoot : toRoot.Find(path);
        if (target == null)
            return null;
        if (value is GameObject)
            return target.gameObject;
        var match = target.GetComponent(value.GetType());
        if (match != null && fieldType.IsInstanceOfType(match))
            return match;
        return target.GetComponent(fieldType);
    }

    private static void Set(FieldInfo field, object target, object value)
    {
        if (value == null || field.FieldType.IsInstanceOfType(value))
            field.SetValue(target, value);
    }

    private static string Path(Transform root, Transform child)
    {
        var parts = new List<string>();
        for (var t = child; t != null && t != root; t = t.parent)
            parts.Insert(0, t.name);
        return string.Join("/", parts);
    }
}

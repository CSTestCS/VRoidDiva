namespace VRoidDiva.Convert;

/// <summary>
/// VRM humanoid bone → DIVA skeleton bones whose motion it should follow. The first candidate
/// present in the stock character's skin is used; plain skeleton bones are listed before the
/// game's EX helper bones (which need their EX definitions copied into the new object).
/// </summary>
public static class BoneMap
{
    public static readonly IReadOnlyDictionary<string, string[]> Candidates = Build();

    private static Dictionary<string, string[]> Build()
    {
        var map = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["hips"] = new[] { "kl_kosi_etc_wj", "n_hara_b_wj_ex" },
            ["spine"] = new[] { "n_hara_b_wj_ex", "n_hara_c_wj_ex", "kl_mune_b_wj" },
            ["chest"] = new[] { "n_hara_c_wj_ex", "kl_mune_b_wj" },
            ["upperChest"] = new[] { "kl_mune_b_wj" },
            ["neck"] = new[] { "kl_kubi", "j_kubi_wj", "n_kubi_wj_ex" },
            ["head"] = new[] { "j_kao_wj", "kl_kao", "cl_kao" },
            ["jaw"] = new[] { "kl_ago_wj", "tl_ago_wj" },
            ["leftEye"] = new[] { "kl_eye_l_wj", "kl_eye_l", "n_eye_l_wj_ex" },
            ["rightEye"] = new[] { "kl_eye_r_wj", "kl_eye_r", "n_eye_r_wj_ex" }
        };

        foreach (var (side, s) in new[] { ("left", "l"), ("right", "r") })
        {
            map[$"{side}Shoulder"] = new[] { $"kl_waki_{s}_wj" };
            map[$"{side}UpperArm"] = new[] { $"j_kata_{s}_wj_cu", $"kl_kata_{s}_wj", $"n_skata_{s}_wj_cd_ex", $"n_up_kata_{s}_ex" };
            map[$"{side}LowerArm"] = new[] { $"j_ude_{s}_wj", $"kl_ude_{s}_wj", $"n_sude_{s}_wj_ex", $"n_hiji_{s}_wj_ex" };
            map[$"{side}Hand"] = new[] { $"kl_te_{s}_wj" };
            map[$"{side}UpperLeg"] = new[] { $"j_momo_{s}_wj", $"kl_momo_{s}_wj", $"n_momo_a_{s}_wj_cd_ex" };
            map[$"{side}LowerLeg"] = new[] { $"j_sune_{s}_wj", $"kl_sune_{s}_wj" };
            map[$"{side}Foot"] = new[] { $"kl_asi_{s}_wj_co", $"kl_asi_{s}_wj" };
            map[$"{side}Toes"] = new[] { $"kl_toe_{s}_wj" };

            // DIVA finger bones: nl_<finger>_<side>_wj, nl_<finger>_b_<side>_wj, nl_<finger>_c_<side>_wj.
            foreach (var (finger, diva) in new[]
                     { ("Index", "hito"), ("Middle", "naka"), ("Ring", "kusu"), ("Little", "ko") })
            {
                map[$"{side}{finger}Proximal"] = new[] { $"nl_{diva}_{s}_wj" };
                map[$"{side}{finger}Intermediate"] = new[] { $"nl_{diva}_b_{s}_wj" };
                map[$"{side}{finger}Distal"] = new[] { $"nl_{diva}_c_{s}_wj" };
            }

            // Thumb: VRM 0.x uses Proximal/Intermediate/Distal, VRM 1.0 Metacarpal/Proximal/Distal.
            // Both are resolved by ThumbFor() because "Proximal" means different joints.
        }

        return map;
    }

    /// <summary>Candidates for a humanoid bone, taking the VRM version into account for thumbs.</summary>
    public static string[] For(string humanBone, bool isVrm0)
    {
        if (humanBone.Contains("Thumb", StringComparison.OrdinalIgnoreCase))
        {
            string s = humanBone.StartsWith("left", StringComparison.OrdinalIgnoreCase) ? "l" : "r";
            string joint = humanBone[(humanBone.IndexOf("Thumb", StringComparison.OrdinalIgnoreCase) + 5)..];
            int level = (isVrm0, joint) switch
            {
                (true, "Proximal") => 0,
                (true, "Intermediate") => 1,
                (true, "Distal") => 2,
                (false, "Metacarpal") => 0,
                (false, "Proximal") => 1,
                (false, "Distal") => 2,
                _ => -1
            };

            return level switch
            {
                0 => new[] { $"nl_oya_{s}_wj" },
                1 => new[] { $"nl_oya_b_{s}_wj" },
                2 => new[] { $"nl_oya_c_{s}_wj" },
                _ => Array.Empty<string>()
            };
        }

        return Candidates.TryGetValue(humanBone, out var list) ? list : Array.Empty<string>();
    }
}

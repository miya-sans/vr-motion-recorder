using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace VRMR
{
    /// <summary>What a mesh of an avatar is. Kemono parts are the animal parts: ears, tail, horns, wings.</summary>
    public enum MeshKind { Body, Hair, Clothes, Underwear, Kemono, Accessory }

    /// <summary>
    ///     Tells what an avatar's mesh is from its name, and from its materials when the name says nothing, following the
    ///     naming common in avatar packages (Cloth_, Costume_, Underwear_, Hair_, Kemono_ and so on).
    /// </summary>
    public static class MeshKinds
    {
        static readonly Regex Hair = Rx("hair|kami|髪|bang|ahoge|maegami|twin.?tail|pony.?tail|side.?tail|braid|odango|アホ毛");

        static readonly Regex Ornament =
            Rx("accessor|acc(_|$| )|ribbon|pin(_|$|[^a-z])|band|clip|ornament|kazari|hat|cap(_|$)|beret|hood|crown|tiara|flower|飾");

        static readonly Regex[] Animal =
        {
            Word("ears?"), Word("tails?"), Word("wings?"), Word("horns?"),
            Rx("kemono|mimi|shippo|tsuno|hane|halo|antenna|whisker|fang|eartail|耳|尻尾|しっぽ|角|羽|翼|獣")
        };

        static readonly Regex Bandaid = Rx("bandage|band.?aid|plaster|絆創膏");

        static readonly Regex Jewelry =
            Rx("glass|megane|眼鏡|piercing|pierce|earring|choker|necklace|pendant|mask|eyepatch|headphone|headset|bell|collar(?!bone)|ring(_|$)|bracelet|bangle|anklet|watch");

        static readonly Regex Prop = Rx("(^|/)(advanced|pet[^/]*|menu|mainmenu|smartphone|phone)(/|$)");

        static readonly Regex[] Underwear =
        {
            Rx("underwear|under_|brassiere|pant(y|ies)|lingerie|inner|下着|shitagi|bikini|swim"), Word("bra"),
            Word("pants")
        };

        static readonly Regex Body =
            Rx("body|face|head|skin|eye(?!patch)|teeth|tooth|tongue|nail|mouth|brow|lash|kao|karada|hada|肌|顔|体|素体|nipple|cheek|tear|blush|shadow|highlight|pupil|iris|matsuge|mayu|kuchi|ha(_|$)|sita");

        static readonly Regex Clothes =
            Rx("^acce$|costume|cloth|outfit|衣装|服|wear|apron|shirt|skirt|short|trouser|shoe|boot|sock|stocking|tights|glove|sleeve|jacket|coat|dress|parka|hoodie|sweater|vest|belt|tie|scarf|cape|leg|arm.?(warmer|cover)|garter|frill|corset|harness|sandal|heel|knee|thigh|sailor|uniform|kimono|bottom|top(_|$)|tops");

        static readonly Regex Costume = Rx("cloth|costume");
        static readonly Regex HairMaterial = Rx("hair|kami|髪");
        static readonly Regex ClothesMaterial = Rx("costume|cloth|outfit|wear|衣装|服");
        static readonly Regex BodyMaterial = Rx("body|face|skin|肌|顔");

        static Regex Rx(string pattern)
        {
            return new Regex(pattern, RegexOptions.CultureInvariant);
        }

        /// <summary>A word in a name: no letters right before or after it ("Heart" holds no "ear").</summary>
        static Regex Word(string word)
        {
            return Rx($"(^|[^a-z]){word}([^a-z]|$)");
        }

        /// <summary>What a mesh is, from its name (a path's last part decides) and its materials' names.</summary>
        public static MeshKind Of(string name, IEnumerable<string> materials = null)
        {
            string full = (name ?? "").ToLowerInvariant();
            string n = full.Substring(full.LastIndexOf('/') + 1);
            var kind = KindOf(full, n, materials);
            return kind == MeshKind.Accessory && Animal.Any(r => r.IsMatch(n)) ? MeshKind.Kemono : kind;
        }

        static MeshKind KindOf(string full, string n, IEnumerable<string> materials)
        {
            if (Prop.IsMatch(full)) return MeshKind.Accessory;
            if (Underwear.Any(r => r.IsMatch(n))) return MeshKind.Underwear;
            if (Hair.IsMatch(n)) return Ornament.IsMatch(n) ? MeshKind.Accessory : MeshKind.Hair;
            if (Animal.Any(r => r.IsMatch(n))) return MeshKind.Accessory;
            if (Bandaid.IsMatch(n)) return MeshKind.Accessory;
            if (Clothes.IsMatch(n) || Costume.IsMatch(full)) return MeshKind.Clothes;
            if (Jewelry.IsMatch(n) || Ornament.IsMatch(n)) return MeshKind.Accessory;
            if (Body.IsMatch(n)) return MeshKind.Body;
            string m = string.Join(" ", materials ?? Array.Empty<string>()).ToLowerInvariant();
            if (HairMaterial.IsMatch(m)) return MeshKind.Hair;
            if (ClothesMaterial.IsMatch(m)) return MeshKind.Clothes;
            if (BodyMaterial.IsMatch(m)) return MeshKind.Body;
            return Animal.Any(r => r.IsMatch(m)) ? MeshKind.Accessory : MeshKind.Clothes;
        }
    }
}

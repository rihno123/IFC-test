using System;
using UnityEngine;

namespace IFZCoop.Game
{
    /// <summary>
    /// IMGUI look modelled on the game's own "HOST CAMPAIGN" panel: near-black panel, centred caps title,
    /// grey caps section headers with a thin rule, label-left rows, dark value boxes, &lt; / &gt; and - / + steppers,
    /// wide flat buttons with a 1-px border. Styles are built lazily inside OnGUI (GUI.skin only exists there).
    /// </summary>
    internal static class Ui
    {
        public static readonly Color Panel = new Color32(14, 15, 17, 246);
        public static readonly Color Field = new Color32(34, 36, 40, 255);
        public static readonly Color FieldHover = new Color32(44, 47, 52, 255);
        public static readonly Color Button = new Color32(40, 42, 47, 255);
        public static readonly Color ButtonHover = new Color32(58, 61, 68, 255);
        public static readonly Color ButtonActive = new Color32(78, 82, 90, 255);
        public static readonly Color Border = new Color32(88, 92, 100, 255);
        public static readonly Color Rule = new Color32(70, 73, 80, 255);
        public static readonly Color Text = new Color32(226, 228, 232, 255);
        public static readonly Color Dim = new Color32(150, 154, 162, 255);
        public static readonly Color Good = new Color32(140, 200, 130, 255);
        public static readonly Color Bad = new Color32(230, 120, 110, 255);
        public static readonly Color Accent = new Color32(225, 190, 110, 255);

        public static GUIStyle Window, Title, Section, Label, Value, TextField, Btn, BtnSelected, BigBtn, Arrow, Small, StatusGood, StatusBad, StatusNormal, ChatLine, Box;
        private static bool _built;

        public static void Ensure()
        {
            if (_built && Window != null && Window.normal.background != null) return;
            _built = true;
            var baseFont = GUI.skin.label.font;

            Window = new GUIStyle(GUI.skin.window)
            {
                padding = new RectOffset(18, 18, 12, 14),
                border = new RectOffset(1, 1, 1, 1),
                margin = new RectOffset(0, 0, 0, 0),
                overflow = new RectOffset(0, 0, 0, 0),
            };
            SetBg(Window, Tex(Panel, Border), Tex(Panel, Border));
            Window.onNormal.background = Window.normal.background;
            Window.normal.textColor = Window.onNormal.textColor = Color.clear; // we draw our own title

            Title = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontSize = 20, fontStyle = FontStyle.Bold, font = baseFont };
            Title.normal.textColor = Text;
            Title.margin = new RectOffset(0, 0, 0, 8);

            Section = new GUIStyle(GUI.skin.label) { fontSize = 12, fontStyle = FontStyle.Bold, margin = new RectOffset(0, 0, 12, 2) };
            Section.normal.textColor = Dim;

            Label = new GUIStyle(GUI.skin.label) { fontSize = 13, alignment = TextAnchor.MiddleLeft, fixedHeight = 24 };
            Label.normal.textColor = Text;

            Small = new GUIStyle(GUI.skin.label) { fontSize = 11, wordWrap = true };
            Small.normal.textColor = Dim;

            Value = new GUIStyle(GUI.skin.label) { fontSize = 13, alignment = TextAnchor.MiddleCenter, fixedHeight = 24, clipping = TextClipping.Clip };
            Value.normal.textColor = Text;

            TextField = new GUIStyle(GUI.skin.textField) { fontSize = 13, alignment = TextAnchor.MiddleCenter, fixedHeight = 24, padding = new RectOffset(6, 6, 3, 3), border = new RectOffset(1, 1, 1, 1) };
            SetBg(TextField, Tex(Field, Field), Tex(FieldHover, Border), Tex(FieldHover, Accent));
            TextField.normal.textColor = TextField.hover.textColor = TextField.focused.textColor = TextField.onFocused.textColor = Text;
            TextField.onFocused.background = TextField.focused.background;

            Btn = new GUIStyle(GUI.skin.button) { fontSize = 13, fontStyle = FontStyle.Bold, fixedHeight = 30, border = new RectOffset(1, 1, 1, 1), margin = new RectOffset(3, 3, 3, 3) };
            SetBg(Btn, Tex(Button, Border), Tex(ButtonHover, Border), null, Tex(ButtonActive, Text));
            Btn.normal.textColor = Btn.hover.textColor = Btn.active.textColor = Text;

            BtnSelected = new GUIStyle(Btn);
            SetBg(BtnSelected, Tex(ButtonActive, Text), Tex(ButtonActive, Text), null, Tex(ButtonActive, Text));

            BigBtn = new GUIStyle(Btn) { fontSize = 15, fixedHeight = 38 };

            Arrow = new GUIStyle(Btn) { fontSize = 14, fixedWidth = 26, fixedHeight = 24, padding = new RectOffset(0, 0, 0, 2), margin = new RectOffset(2, 2, 0, 0) };
            SetBg(Arrow, Tex(Field, Field), Tex(FieldHover, Border), null, Tex(ButtonActive, Text));

            Box = new GUIStyle(GUI.skin.box) { padding = new RectOffset(8, 8, 6, 6), border = new RectOffset(1, 1, 1, 1) };
            SetBg(Box, Tex(new Color32(22, 23, 26, 255), Rule));

            ChatLine = new GUIStyle(GUI.skin.label) { fontSize = 12, wordWrap = true, margin = new RectOffset(0, 0, 0, 0), padding = new RectOffset(0, 0, 1, 1) };
            ChatLine.normal.textColor = Text;

            StatusNormal = new GUIStyle(GUI.skin.label) { fontSize = 12, wordWrap = true, alignment = TextAnchor.MiddleCenter };
            StatusNormal.normal.textColor = Dim;
            StatusGood = new GUIStyle(StatusNormal); StatusGood.normal.textColor = Good;
            StatusBad = new GUIStyle(StatusNormal); StatusBad.normal.textColor = Bad;
        }

        private static void SetBg(GUIStyle s, Texture2D normal, Texture2D hover = null, Texture2D focused = null, Texture2D active = null)
        {
            s.normal.background = normal;
            s.hover.background = hover ?? normal;
            s.focused.background = focused ?? hover ?? normal;
            s.active.background = active ?? hover ?? normal;
            s.onNormal.background = normal; s.onHover.background = hover ?? normal; s.onActive.background = active ?? hover ?? normal;
        }

        /// <summary>4x4 texture: fill colour with a 1-px border (9-sliced via style.border).</summary>
        private static Texture2D Tex(Color fill, Color edge)
        {
            var t = new Texture2D(4, 4, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
            for (int y = 0; y < 4; y++)
                for (int x = 0; x < 4; x++)
                    t.SetPixel(x, y, (x == 0 || y == 0 || x == 3 || y == 3) ? edge : fill);
            t.Apply();
            return t;
        }

        // ------------------------------------------------------------------ widgets

        public static void SectionHeader(string caps)
        {
            GUILayout.Label(caps.ToUpperInvariant(), Section);
            var r = GUILayoutUtility.GetRect(1, 1, GUILayout.ExpandWidth(true));
            var old = GUI.color; GUI.color = Rule;
            GUI.DrawTexture(r, Texture2D.whiteTexture);
            GUI.color = old;
            GUILayout.Space(4);
        }

        private const float LabelWidth = 150;

        public static string TextRow(string label, string value, int max, bool password = false, bool enabled = true)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, Label, GUILayout.Width(LabelWidth));
            bool old = GUI.enabled; GUI.enabled = enabled && old;
            value = password ? GUILayout.PasswordField(value ?? "", '*', max, TextField) : GUILayout.TextField(value ?? "", max, TextField);
            GUI.enabled = old;
            GUILayout.EndHorizontal();
            return value;
        }

        public static void InfoRow(string label, string value, GUIStyle valueStyle = null)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, Label, GUILayout.Width(LabelWidth));
            GUILayout.Label(value, valueStyle ?? Value);
            GUILayout.EndHorizontal();
        }

        /// <summary>"Max players   [-]   4   [+]" like the game.</summary>
        public static int Stepper(string label, int value, int min, int max)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, Label, GUILayout.Width(LabelWidth));
            if (GUILayout.Button("-", Arrow) && value > min) value--;
            GUILayout.Label(value.ToString(), Value);
            if (GUILayout.Button("+", Arrow) && value < max) value++;
            GUILayout.EndHorizontal();
            return value;
        }

        /// <summary>"Shared save   [&lt;]  name  [&gt;]". Returns -1/0/+1 for the arrow pressed.</summary>
        public static int Selector(string label, string value, bool enabled = true)
        {
            int delta = 0;
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, Label, GUILayout.Width(LabelWidth));
            bool old = GUI.enabled; GUI.enabled = enabled && old;
            if (GUILayout.Button("<", Arrow)) delta = -1;
            GUILayout.Label(value, Value);
            if (GUILayout.Button(">", Arrow)) delta = 1;
            GUI.enabled = old;
            GUILayout.EndHorizontal();
            return delta;
        }

        public static bool Tab(string text, bool selected, bool enabled = true)
        {
            bool old = GUI.enabled; GUI.enabled = enabled && old;
            bool r = GUILayout.Button(text, selected ? BtnSelected : Btn, GUILayout.ExpandWidth(true));
            GUI.enabled = old;
            return r;
        }

        public static bool Big(string text, bool enabled = true)
        {
            bool old = GUI.enabled; GUI.enabled = enabled && old;
            bool r = GUILayout.Button(text, BigBtn, GUILayout.ExpandWidth(true));
            GUI.enabled = old;
            return r;
        }
    }
}

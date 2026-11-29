using System.Drawing;
using System.Windows.Forms;

namespace Daelink
{
    /// <summary>Daelink brand colours and control styling (matches the site: night, navy, brass, ivory).</summary>
    static class Brand
    {
        public static readonly Color Night = Color.FromArgb(0x0D, 0x14, 0x24);
        public static readonly Color Navy = Color.FromArgb(0x1C, 0x2B, 0x4A);
        public static readonly Color Brass = Color.FromArgb(0xD9, 0xA5, 0x4C);
        public static readonly Color Brass2 = Color.FromArgb(0xE7, 0xBE, 0x74);
        public static readonly Color Sand = Color.FromArgb(0xE8, 0xDF, 0xD0);
        public static readonly Color Ivory = Color.FromArgb(0xF6, 0xF2, 0xEB);
        public static readonly Color Muted = Color.FromArgb(0x5B, 0x66, 0x7A);

        /// <summary>Dark band with the mark, the name and a brass line, like the site's hero.</summary>
        public static Panel Header(string line)
        {
            var h = new Panel { Location = Point.Empty, Size = new Size(360, 64), BackColor = Night };
            var mark = new PictureBox
            {
                Location = new Point(18, 16), Size = new Size(32, 32), SizeMode = PictureBoxSizeMode.Zoom,
                Image = new Icon(Program.AppIcon, 32, 32).ToBitmap(),
            };
            var name = new Label
            {
                Text = "Daelink", Location = new Point(58, 12), AutoSize = true,
                ForeColor = Ivory, Font = new Font("Segoe UI Semibold", 13f),
            };
            var tag = new Label
            {
                Text = line, Location = new Point(60, 37), AutoSize = true,
                ForeColor = Brass, Font = new Font("Segoe UI", 8.5f),
            };
            h.Controls.AddRange(new Control[] { mark, name, tag });
            return h;
        }

        /// <summary>Flat navy-outlined buttons and night text for everything under root.</summary>
        public static void Apply(Control root)
        {
            foreach (Control c in root.Controls)
            {
                if (c is Button b)
                {
                    b.FlatStyle = FlatStyle.Flat;
                    b.FlatAppearance.BorderColor = Navy;
                    b.FlatAppearance.BorderSize = 1;
                    b.FlatAppearance.MouseOverBackColor = Sand;
                    b.FlatAppearance.MouseDownBackColor = Brass2;
                    b.BackColor = Ivory;
                    b.ForeColor = Navy;
                    b.Font = new Font("Segoe UI Semibold", 9.5f);
                    b.Cursor = Cursors.Hand;
                    b.UseVisualStyleBackColor = false;
                }
                else if (c is GroupBox g) { g.ForeColor = Navy; Apply(g); }
                else if (c is TabPage tp) { tp.BackColor = Ivory; Apply(tp); }
                else if (c is TabControl || c is Panel) Apply(c);
                else if (c is CheckBox || c is RadioButton) c.ForeColor = Night;
                else if (c is TextBox t) { t.BorderStyle = BorderStyle.FixedSingle; t.BackColor = Color.White; }
                else if (c is Label l && l.ForeColor != Muted) l.ForeColor = Night;
            }
        }

        /// <summary>The one main action: brass fill, night text.</summary>
        public static void Primary(Button b)
        {
            b.BackColor = Brass;
            b.ForeColor = Night;
            b.FlatAppearance.BorderColor = Brass;
            b.FlatAppearance.MouseOverBackColor = Brass2;
            b.FlatAppearance.MouseDownBackColor = Brass2;
        }
    }
}

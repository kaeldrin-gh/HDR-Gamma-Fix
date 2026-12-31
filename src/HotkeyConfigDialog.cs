using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace SystemTrayApp
{
    public readonly record struct HotkeyConfigValues(
        bool HotkeysEnabled,
        uint GammaModifiers,
        uint GammaVk,
        uint DefaultModifiers,
        uint DefaultVk,
        uint ToggleModifiers,
        uint ToggleVk);

    /// <summary>
    /// Dialog to configure the global hotkeys (apply, revert, and optional single toggle),
    /// with per-action unbinding ("None"), a master enable toggle, and inline validation before
    /// closing. Uses a TableLayoutPanel + AutoSize so it scales cleanly at any DPI or text size.
    /// </summary>
    public class HotkeyConfigDialog : Form
    {
        private readonly CheckBox _enableHotkeysCheckBox;
        private readonly Label _gammaLabel;
        private readonly Label _defaultLabel;
        private readonly Label _toggleLabel;
        private readonly ComboBox _gammaModifiers;
        private readonly ComboBox _gammaKeys;
        private readonly ComboBox _defaultModifiers;
        private readonly ComboBox _defaultKeys;
        private readonly ComboBox _toggleModifiers;
        private readonly ComboBox _toggleKeys;
        private readonly Label _errorLabel;
        private readonly Func<HotkeyConfigValues, string?>? _validateAndApply;

        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public HotkeyConfigValues Result { get; private set; }

        public HotkeyConfigDialog(
            HotkeyConfigValues current,
            Func<HotkeyConfigValues, string?>? validateAndApply = null)
        {
            Result = current;
            _validateAndApply = validateAndApply;

            Text = "Configure Hotkeys";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterScreen;
            Font = SystemFonts.MessageBoxFont;
            AutoScaleDimensions = new SizeF(7F, 15F);
            AutoScaleMode = AutoScaleMode.Font;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(12);

            var layout = new TableLayoutPanel
            {
                ColumnCount = 3,
                RowCount = 6,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Dock = DockStyle.Fill
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            _enableHotkeysCheckBox = new CheckBox
            {
                Text = "Enable global hotkeys",
                AutoSize = true,
                Checked = current.HotkeysEnabled,
                Margin = new Padding(0, 0, 0, 8)
            };
            _enableHotkeysCheckBox.CheckedChanged += (s, e) =>
            {
                ClearError();
                UpdateControlsEnabled();
            };
            layout.Controls.Add(_enableHotkeysCheckBox, 0, 0);
            layout.SetColumnSpan(_enableHotkeysCheckBox, 3);

            _gammaLabel = CreateRowLabel("Apply sRGB to Gamma:");
            _defaultLabel = CreateRowLabel("Revert to Default:");
            _toggleLabel = CreateRowLabel("Toggle On/Off:");

            (_gammaModifiers, _gammaKeys) = CreateHotkeyCombos(current.GammaModifiers, current.GammaVk);
            (_defaultModifiers, _defaultKeys) = CreateHotkeyCombos(current.DefaultModifiers, current.DefaultVk);
            (_toggleModifiers, _toggleKeys) = CreateHotkeyCombos(current.ToggleModifiers, current.ToggleVk);

            AddHotkeyRow(layout, 1, _gammaLabel, _gammaModifiers, _gammaKeys);
            AddHotkeyRow(layout, 2, _defaultLabel, _defaultModifiers, _defaultKeys);
            AddHotkeyRow(layout, 3, _toggleLabel, _toggleModifiers, _toggleKeys);

            _errorLabel = new Label
            {
                ForeColor = Color.Firebrick,
                AutoSize = true,
                MaximumSize = new Size(340, 0),
                Visible = false,
                Margin = new Padding(0, 6, 0, 2)
            };
            layout.Controls.Add(_errorLabel, 0, 4);
            layout.SetColumnSpan(_errorLabel, 3);

            var buttons = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.RightToLeft,
                AutoSize = true,
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 10, 0, 0)
            };
            var cancelButton = new Button
            {
                Text = "Cancel",
                DialogResult = DialogResult.Cancel,
                AutoSize = true,
                MinimumSize = new Size(82, 0)
            };
            var saveButton = new Button
            {
                Text = "Save",
                AutoSize = true,
                MinimumSize = new Size(82, 0)
            };
            saveButton.Click += OnSaveClick;
            buttons.Controls.AddRange(new Control[] { cancelButton, saveButton });
            layout.Controls.Add(buttons, 0, 5);
            layout.SetColumnSpan(buttons, 3);

            Controls.Add(layout);
            AcceptButton = saveButton;
            CancelButton = cancelButton;

            UpdateControlsEnabled();
        }

        private static Label CreateRowLabel(string text) => new Label
        {
            Text = text,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 4, 10, 4)
        };

        private (ComboBox Modifiers, ComboBox Keys) CreateHotkeyCombos(uint modifiers, uint vk)
        {
            var modCombo = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Width = 124,
                Margin = new Padding(0, 3, 6, 3)
            };
            modCombo.Items.Add("None");
            foreach (var opt in HotkeySettings.ModifierOptions)
            {
                modCombo.Items.Add(opt.Name);
            }

            var keyCombo = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Width = 70,
                Margin = new Padding(0, 3, 0, 3)
            };
            foreach (var opt in HotkeySettings.KeyOptions)
            {
                keyCombo.Items.Add(opt.Name);
            }

            if (HotkeySettings.IsBound(modifiers, vk))
            {
                modCombo.SelectedIndex = IndexOfModifiers(modifiers) + 1;
                keyCombo.SelectedIndex = IndexOfKey(vk);
            }
            else
            {
                modCombo.SelectedIndex = 0; // "None"
                keyCombo.SelectedIndex = 0;
            }

            modCombo.SelectedIndexChanged += (s, e) =>
            {
                ClearError();
                UpdateControlsEnabled();
            };
            keyCombo.SelectedIndexChanged += (s, e) => ClearError();

            return (modCombo, keyCombo);
        }

        private static void AddHotkeyRow(TableLayoutPanel layout, int row, Label label, ComboBox modCombo, ComboBox keyCombo)
        {
            layout.Controls.Add(label, 0, row);
            layout.Controls.Add(modCombo, 1, row);
            layout.Controls.Add(keyCombo, 2, row);
        }

        private void UpdateControlsEnabled()
        {
            bool master = _enableHotkeysCheckBox.Checked;
            _gammaLabel.Enabled = master;
            _defaultLabel.Enabled = master;
            _toggleLabel.Enabled = master;

            _gammaModifiers.Enabled = master;
            _gammaKeys.Enabled = master && _gammaModifiers.SelectedIndex > 0;

            _defaultModifiers.Enabled = master;
            _defaultKeys.Enabled = master && _defaultModifiers.SelectedIndex > 0;

            _toggleModifiers.Enabled = master;
            _toggleKeys.Enabled = master && _toggleModifiers.SelectedIndex > 0;
        }

        private void ClearError()
        {
            if (_errorLabel.Visible)
            {
                _errorLabel.Visible = false;
                _errorLabel.Text = "";
            }
        }

        private void ShowError(string message)
        {
            _errorLabel.Text = message;
            _errorLabel.Visible = true;
        }

        private (uint Modifiers, uint Vk) ReadRow(ComboBox modCombo, ComboBox keyCombo)
        {
            if (modCombo.SelectedIndex <= 0)
            {
                return (0, 0);
            }
            return (
                HotkeySettings.ModifierOptions[modCombo.SelectedIndex - 1].Flags,
                HotkeySettings.KeyOptions[keyCombo.SelectedIndex].Vk);
        }

        private void OnSaveClick(object? sender, EventArgs e)
        {
            var (gammaMod, gammaVk) = ReadRow(_gammaModifiers, _gammaKeys);
            var (defaultMod, defaultVk) = ReadRow(_defaultModifiers, _defaultKeys);
            var (toggleMod, toggleVk) = ReadRow(_toggleModifiers, _toggleKeys);

            var values = new HotkeyConfigValues(
                _enableHotkeysCheckBox.Checked,
                gammaMod, gammaVk,
                defaultMod, defaultVk,
                toggleMod, toggleVk);

            if (values.HotkeysEnabled)
            {
                string? dupError = FindDuplicateHotkeyError(values);
                if (dupError != null)
                {
                    ShowError(dupError);
                    return;
                }
            }

            if (_validateAndApply != null)
            {
                string? applyError = _validateAndApply(values);
                if (applyError != null)
                {
                    ShowError(applyError);
                    return;
                }
            }

            Result = values;
            DialogResult = DialogResult.OK;
            Close();
        }

        internal static string? FindDuplicateHotkeyError(HotkeyConfigValues values)
        {
            var bound = new List<(string Label, uint Mod, uint Vk)>();
            if (HotkeySettings.IsBound(values.GammaModifiers, values.GammaVk))
                bound.Add(("Apply", values.GammaModifiers, values.GammaVk));
            if (HotkeySettings.IsBound(values.DefaultModifiers, values.DefaultVk))
                bound.Add(("Revert", values.DefaultModifiers, values.DefaultVk));
            if (HotkeySettings.IsBound(values.ToggleModifiers, values.ToggleVk))
                bound.Add(("Toggle", values.ToggleModifiers, values.ToggleVk));

            for (int i = 0; i < bound.Count; i++)
            {
                for (int j = i + 1; j < bound.Count; j++)
                {
                    if (bound[i].Mod == bound[j].Mod && bound[i].Vk == bound[j].Vk)
                    {
                        return $"{bound[i].Label} and {bound[j].Label} cannot use the same hotkey ({HotkeySettings.Format(bound[i].Mod, bound[i].Vk)}).";
                    }
                }
            }
            return null;
        }

        private static int IndexOfModifiers(uint flags)
        {
            for (int i = 0; i < HotkeySettings.ModifierOptions.Length; i++)
            {
                if (HotkeySettings.ModifierOptions[i].Flags == flags)
                {
                    return i;
                }
            }
            return 0;
        }

        private static int IndexOfKey(uint vk)
        {
            for (int i = 0; i < HotkeySettings.KeyOptions.Length; i++)
            {
                if (HotkeySettings.KeyOptions[i].Vk == vk)
                {
                    return i;
                }
            }
            return 0;
        }
    }
}

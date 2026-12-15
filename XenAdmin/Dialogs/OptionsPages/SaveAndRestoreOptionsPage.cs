/* Copyright (c) Cloud Software Group, Inc. 
 * 
 * Redistribution and use in source and binary forms, 
 * with or without modification, are permitted provided 
 * that the following conditions are met: 
 * 
 * *   Redistributions of source code must retain the above 
 *     copyright notice, this list of conditions and the 
 *     following disclaimer. 
 * *   Redistributions in binary form must reproduce the above 
 *     copyright notice, this list of conditions and the 
 *     following disclaimer in the documentation and/or other 
 *     materials provided with the distribution. 
 * 
 * THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND 
 * CONTRIBUTORS "AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, 
 * INCLUDING, BUT NOT LIMITED TO, THE IMPLIED WARRANTIES OF 
 * MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE 
 * DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR 
 * CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL, 
 * SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, 
 * BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR 
 * SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS 
 * INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY, 
 * WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING 
 * NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE 
 * OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF 
 * SUCH DAMAGE.
 */

using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;
using XenAdmin.Core;
using XenAdmin.Dialogs.RestoreSession;
using XenCenterLib;
using XenCenterLib.Fido2;


namespace XenAdmin.Dialogs.OptionsPages
{
    /// <summary>
    /// The page is used to set whether or not to save server usernames and passwords
    /// and whether a main password should be set to protect these passwords
    /// </summary>
    public partial class SaveAndRestoreOptionsPage : UserControl, IOptionsPage
    {
        private static readonly log4net.ILog log = log4net.LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>
        /// The vault and main key as edited on this page; null when no main password is set.
        /// Committed to the settings and <see cref="Program.MainKey"/> only on Save.
        /// </summary>
        private MainKeyVault _vault;
        private byte[] _mainKey;

        private CheckBox _helloCheckBox;
        private bool _helloSupported;

        private CheckBox _securityKeyCheckBox;
        private Button _addSecurityKeyButton;

        /// <summary>
        /// Whether to save the server list on OK
        /// </summary>
        protected internal bool SaveAllAfter { get; set; }

        public SaveAndRestoreOptionsPage()
        {
            InitializeComponent();
            saveStateLabel.Text = string.Format(saveStateLabel.Text, BrandManager.BrandConsole);
            AddHelloCheckBox();
            AddSecurityKeyControls();

            // The designer gives the group box a fixed height that only fits its two designed
            // rows, so it is resized to its content whenever the content is laid out: when the
            // rows added above are shown or hidden, or the label rewraps at a new width.
            tableLayoutPanel2.Layout += (sender, e) => FitMainPasswordGroupBox();
        }

        private void FitMainPasswordGroupBox()
        {
            int contentHeight = tableLayoutPanel2.GetPreferredSize(new Size(tableLayoutPanel2.Width, 0)).Height;
            int chromeHeight = mainPasswordGroupBox.Height - mainPasswordGroupBox.DisplayRectangle.Height;
            int height = contentHeight + chromeHeight;

            if (mainPasswordGroupBox.Height != height)
                mainPasswordGroupBox.Height = height;
        }

        /// <summary>
        /// Adds the security key checkbox and "add another key" button in a new row. Like the
        /// Windows Hello checkbox, they stay hidden where security keys cannot be used, unless
        /// security key slots already exist and so must remain removable.
        /// </summary>
        private void AddSecurityKeyControls()
        {
            _securityKeyCheckBox = new CheckBox
            {
                AutoSize = true,
                AutoCheck = false,
                Margin = requireMainPasswordCheckBox.Margin,
                Text = UnlockStrings.Get("FIDO2_ALLOW_UNLOCK"),
                UseVisualStyleBackColor = true,
                Visible = false
            };
            _securityKeyCheckBox.Click += async (sender, e) => await SecurityKeyCheckBoxClickedAsync();

            _addSecurityKeyButton = new Button
            {
                AutoSize = true,
                Margin = changeMainPasswordButton.Margin,
                Text = UnlockStrings.Get("FIDO2_ADD_KEY"),
                UseVisualStyleBackColor = true,
                Visible = false
            };
            _addSecurityKeyButton.Click += async (sender, e) => await EnrollSecurityKeyAsync();

            tableLayoutPanel2.RowCount++;
            tableLayoutPanel2.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            tableLayoutPanel2.Controls.Add(_securityKeyCheckBox, 0, tableLayoutPanel2.RowCount - 1);
            tableLayoutPanel2.Controls.Add(_addSecurityKeyButton, 1, tableLayoutPanel2.RowCount - 1);
        }

        private int SecurityKeyCount => _vault?.GetSecretSlots(Fido2Unlock.SLOT_TYPE).Count ?? 0;

        private void UpdateSecurityKeyControls()
        {
            bool passwordSet = requireMainPasswordCheckBox.Checked && _vault != null;
            bool available = SecurityKey.IsAvailable;
            int count = SecurityKeyCount;

            _securityKeyCheckBox.Visible = available || count > 0;
            _securityKeyCheckBox.Enabled = passwordSet && (available || count > 0);
            _securityKeyCheckBox.Checked = passwordSet && count > 0;
            _securityKeyCheckBox.Text = count > 1
                ? string.Format(UnlockStrings.Get("FIDO2_ALLOW_UNLOCK_COUNT"), count)
                : UnlockStrings.Get("FIDO2_ALLOW_UNLOCK");

            _addSecurityKeyButton.Visible = _securityKeyCheckBox.Visible;
            _addSecurityKeyButton.Enabled = passwordSet && available && count > 0;
        }

        private async Task SecurityKeyCheckBoxClickedAsync()
        {
            if (_vault == null || _mainKey == null)
                return;

            // Removing unlock methods needs no verification: the password slot remains
            if (_securityKeyCheckBox.Checked)
            {
                _vault.RemoveSecretSlots(Fido2Unlock.SLOT_TYPE);
                UpdateSecurityKeyControls();
                return;
            }

            await EnrollSecurityKeyAsync();
        }

        private async Task EnrollSecurityKeyAsync()
        {
            if (_vault == null || _mainKey == null)
                return;

            tableLayoutPanel2.Enabled = false;
            try
            {
                await SecurityKey.EnrollAsync(_vault, _mainKey, this);
            }
            catch (Exception ex)
            {
                log.Warn("Security key enrolment failed", ex);
                using (var dlg = new WarningDialog(string.Format(UnlockStrings.Get("FIDO2_SETUP_FAILED"), ex.Message)))
                    dlg.ShowDialog(this);
            }
            finally
            {
                if (!IsDisposed)
                {
                    tableLayoutPanel2.Enabled = true;
                    UpdateSecurityKeyControls();
                }
            }
        }

        /// <summary>
        /// Adds the Windows Hello checkbox in a new row below the main password checkbox. It
        /// stays hidden where Windows Hello is not available, unless a Hello slot already
        /// exists and so must remain removable.
        /// </summary>
        private void AddHelloCheckBox()
        {
            _helloCheckBox = new CheckBox
            {
                AutoSize = true,
                AutoCheck = false,
                Margin = requireMainPasswordCheckBox.Margin,
                Text = UnlockStrings.Get("WINDOWS_HELLO_ALLOW_UNLOCK"),
                UseVisualStyleBackColor = true,
                Visible = false
            };
            _helloCheckBox.Click += async (sender, e) => await HelloCheckBoxClickedAsync();

            tableLayoutPanel2.RowCount++;
            tableLayoutPanel2.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            tableLayoutPanel2.Controls.Add(_helloCheckBox, 0, tableLayoutPanel2.RowCount - 1);
            tableLayoutPanel2.SetColumnSpan(_helloCheckBox, 2);
        }

        private bool HasHelloSlot => _vault != null && _vault.GetSecretSlots(WindowsHello.SLOT_TYPE).Count > 0;

        /// <summary>
        /// Refreshes all quick unlock controls (Windows Hello and security keys) from the
        /// page's current vault and password state.
        /// </summary>
        private void UpdateQuickUnlockControls()
        {
            bool passwordSet = requireMainPasswordCheckBox.Checked && _vault != null;

            _helloCheckBox.Visible = _helloSupported || HasHelloSlot;
            _helloCheckBox.Enabled = passwordSet && (_helloSupported || HasHelloSlot);
            _helloCheckBox.Checked = passwordSet && HasHelloSlot;

            UpdateSecurityKeyControls();
        }

        private async Task DetectHelloSupportAsync()
        {
            _helloSupported = await WindowsHello.IsSupportedAsync();
            if (!IsDisposed)
                UpdateQuickUnlockControls();
        }

        private async Task HelloCheckBoxClickedAsync()
        {
            if (_vault == null || _mainKey == null)
                return;

            // Removing an unlock method needs no verification: the password slot remains
            if (_helloCheckBox.Checked)
            {
                _vault.RemoveSecretSlots(WindowsHello.SLOT_TYPE);
                UpdateQuickUnlockControls();
                return;
            }

            tableLayoutPanel2.Enabled = false;
            try
            {
                await WindowsHello.EnrollAsync(_vault, _mainKey);
            }
            catch (Exception ex)
            {
                log.Warn("Windows Hello enrolment failed", ex);
                using (var dlg = new WarningDialog(string.Format(UnlockStrings.Get("WINDOWS_HELLO_SETUP_FAILED"), ex.Message)))
                    dlg.ShowDialog(this);
            }
            finally
            {
                if (!IsDisposed)
                {
                    tableLayoutPanel2.Enabled = true;
                    UpdateQuickUnlockControls();
                }
            }
        }

        private void SaveEverything()
        {
            if (!Registry.AllowCredentialSave)
                return;

            string[] previousSlots = Properties.Settings.Default.MainKeySlots;

            if (!saveStateCheckBox.Checked)
            {
                Properties.Settings.Default.SaveSession = false;
                Properties.Settings.Default.RequirePass = false;
                Properties.Settings.Default.MainKeySlots = Array.Empty<string>();

                Program.MainKey = null;
            }
            else if (!requireMainPasswordCheckBox.Checked || _vault == null)
            {
                Properties.Settings.Default.SaveSession = true;
                Properties.Settings.Default.RequirePass = false;
                Properties.Settings.Default.MainKeySlots = Array.Empty<string>();

                Program.MainKey = null;
            }
            else
            {
                Properties.Settings.Default.SaveSession = true;
                Properties.Settings.Default.RequirePass = true;
                Properties.Settings.Default.MainKeySlots = _vault.Serialize();

                Program.MainKey = _mainKey;
            }

            // Fire and forget: deletion needs no prompt and failures are only logged
            _ = WindowsHello.DeleteRemovedCredentialsAsync(previousSlots, Properties.Settings.Default.MainKeySlots);

            if (SaveAllAfter)
                Settings.SaveServerList();
        }
        
        #region Control event handlers

        private void changeMainPasswordButton_Click(object sender, EventArgs e)
        {
            using (var changePassword = new ChangeMainPasswordDialog(VerifyMainPassword))
            {
                if (changePassword.ShowDialog(this) == DialogResult.OK)
                {
                    // The main key is kept, so slots for other unlock methods stay valid
                    Cursor.Current = Cursors.WaitCursor;
                    try
                    {
                        _vault.SetPassword(changePassword.NewPassword, _mainKey);
                    }
                    finally
                    {
                        Cursor.Current = Cursors.Default;
                    }
                }
            }
        }

        private bool VerifyMainPassword(string password)
        {
            return _vault != null && _vault.TryUnlockWithPassword(password, out _);
        }

        private void requireMainPasswordCheckBox_Click(object sender, EventArgs e)
        {
            // requireCoordinatorPasswordCheckBox.Checked was the state before the click
            // if previously checked, the user is trying to clear it => request authorization
            // if previously unchecked, the user is trying to set a password

            if (requireMainPasswordCheckBox.Checked)
            {
                using (var enterPassword = new EnterMainPasswordDialog(VerifyMainPassword))
                {
                    if (enterPassword.ShowDialog(this) == DialogResult.OK)
                    {
                        _vault = null;
                        _mainKey = null;
                        requireMainPasswordCheckBox.Checked = false;
                        changeMainPasswordButton.Enabled = false;
                    }
                }
            }
            else
            {
                System.Diagnostics.Debug.Assert(_vault == null, "Main password is set, but not reflected on GUI");

                if (_vault == null)
                {
                    // no previous password existed => set a new one
                    using (var setPassword = new SetMainPasswordDialog())
                    {
                        if (setPassword.ShowDialog(this) == DialogResult.OK)
                        {
                            Cursor.Current = Cursors.WaitCursor;
                            try
                            {
                                _vault = MainKeyVault.CreateWithPassword(setPassword.NewPassword, out _mainKey);
                            }
                            finally
                            {
                                Cursor.Current = Cursors.Default;
                            }
                            requireMainPasswordCheckBox.Checked = true;
                            changeMainPasswordButton.Enabled = true;
                        }
                    }
                }
                else
                {
                    // a previous password existed (should never get here but just in case)
                    // enable button to facilitate password change
                    requireMainPasswordCheckBox.Checked = true;
                    changeMainPasswordButton.Enabled = true;
                }
            }

            UpdateQuickUnlockControls();
        }

        private void saveStateCheckBox_Click(object sender, EventArgs e)
        {
            // need to prevent the user from going to an open terminal and clearing
            // the save state, then setting the coordinator password to anything they like

            // saveStateCheckBox.Checked was the state before the click
            // if previously checked, the user is trying to clear it => authorization maybe required
            // (depending on the state of the requireCoordinatorPasswordCheckBox; this should be cleared too if checked)

            if (saveStateCheckBox.Checked && requireMainPasswordCheckBox.Checked)
            {
                using (var enterPassword = new EnterMainPasswordDialog(VerifyMainPassword))
                {
                    if (enterPassword.ShowDialog(this) == DialogResult.OK)
                    {
                        _vault = null;
                        _mainKey = null;
                        saveStateCheckBox.Checked = false;
                        requireMainPasswordCheckBox.Checked = false;
                        mainPasswordGroupBox.Enabled = false;
                    }
                }
            }
            else
            {
                saveStateCheckBox.Checked = !saveStateCheckBox.Checked;
                mainPasswordGroupBox.Enabled = saveStateCheckBox.Checked;
                changeMainPasswordButton.Enabled = requireMainPasswordCheckBox.Checked;
            }

            UpdateQuickUnlockControls();
        }

        #endregion

        #region IOptionsPage Members

        public void Build()
        {
            bool allowCredSave = Registry.AllowCredentialSave;
            bool saveSession = Properties.Settings.Default.SaveSession;
            bool reqPass = Properties.Settings.Default.RequirePass;

            saveStateLabel.Enabled = allowCredSave;
            saveStateCheckBox.Enabled = allowCredSave;
            
            saveStateCheckBox.Checked = saveSession && allowCredSave;
            mainPasswordGroupBox.Enabled = saveSession && allowCredSave;
            
            _mainKey = Program.MainKey;
            _vault = _mainKey != null ? MainKeyVault.Deserialize(Properties.Settings.Default.MainKeySlots) : null;
            if (_vault == null)
                _mainKey = null;

            requireMainPasswordCheckBox.Checked = reqPass && _vault != null && allowCredSave;
            changeMainPasswordButton.Enabled = reqPass && _vault != null && allowCredSave;

            UpdateQuickUnlockControls();
            _ = DetectHelloSupportAsync();
        }

        public bool IsValidToSave(out Control control, out string invalidReason)
        {
            control = null;
            invalidReason = null;
            return true;
        }

        public void ShowValidationMessages(Control control, string message)
        {
        }

        public void HideValidationMessages()
        {
        }

        public void Save()
        {
            SaveEverything();
        }

        #endregion

        #region IVerticalTab Members

        public override string Text => Messages.SAVE_AND_RESTORE;

        public string SubText => Messages.SAVE_AND_RESTORE_DESC;

        public Image Image => Images.StaticImages._000_BackupMetadata_h32bit_16;

        #endregion
    }
}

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
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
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
    /// <remarks>
    /// Changes that weaken or widen access to the saved credentials ask for the main password:
    /// turning the password off, clearing the saved session, adding a quick unlock method
    /// (once per visit to the page) and removing one. Removing a quick unlock method also
    /// replaces the main key, so a copy of the settings taken while it was enrolled cannot
    /// open the list saved afterwards; the remaining quick unlock methods wrap the old key and
    /// are removed with it.
    /// </remarks>
    public partial class SaveAndRestoreOptionsPage : UserControl, IOptionsPage
    {
        private static readonly log4net.ILog log = log4net.LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        /// <summary>
        /// The vault and main key as edited on this page; null when no main password is set.
        /// Committed to the settings and <see cref="Program.MainKey"/> only on Save.
        /// </summary>
        private MainKeyVault _vault;
        private byte[] _mainKey;

        /// <summary>
        /// The saved session is protected by a main password but was not unlocked when the
        /// application started, so the page holds no main key. Saving leaves the protected
        /// session untouched unless the user explicitly chooses to discard it.
        /// </summary>
        private bool _locked;

        /// <summary>
        /// The user has entered or set the main password on this visit to the page.
        /// </summary>
        private bool _passwordConfirmed;

        /// <summary>
        /// A Windows Hello or security key enrolment is in progress; the page is disabled and
        /// the dialog cannot be closed until it finishes.
        /// </summary>
        private bool _enrolling;

        private bool _saved;

        /// <summary>
        /// Windows Hello credentials created on this visit, deleted again unless the saved
        /// settings still refer to them.
        /// </summary>
        private readonly List<string> _createdHelloCredentials = new List<string>();

        /// <summary>
        /// Base64 credential IDs of Hello slots whose credentials exist on this machine.
        /// </summary>
        private readonly HashSet<string> _localHelloCredentials = new HashSet<string>();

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

            Disposed += (sender, e) => DeleteUnsavedHelloCredentials();
        }

        private void FitMainPasswordGroupBox()
        {
            int contentHeight = tableLayoutPanel2.GetPreferredSize(new Size(tableLayoutPanel2.Width, 0)).Height;
            int chromeHeight = mainPasswordGroupBox.Height - mainPasswordGroupBox.DisplayRectangle.Height;
            int height = contentHeight + chromeHeight;

            if (mainPasswordGroupBox.Height != height)
            {
                mainPasswordGroupBox.Height = height;
                RequiredHeightChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>
        /// Raised when the main password group box is resized to its content, so that a host
        /// that does not size itself to the page (such as SaveAndRestoreDialog) can resize.
        /// </summary>
        public event EventHandler RequiredHeightChanged;

        /// <summary>
        /// The height the page needs to show all of its content at its current width.
        /// </summary>
        public int RequiredHeight =>
            tableLayoutPanel1.GetPreferredSize(new Size(tableLayoutPanel1.Width, 0)).Height + Padding.Vertical;

        private void DeleteUnsavedHelloCredentials()
        {
            if (!_saved && _createdHelloCredentials.Count > 0)
                _ = WindowsHello.DeleteCredentialsAsync(_createdHelloCredentials.ToList());
        }

        #region Quick unlock controls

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

        private bool PasswordSet => requireMainPasswordCheckBox.Checked && _vault != null;

        private IList<SecretSlot> HelloSlots => _vault?.GetSecretSlots(WindowsHello.SLOT_TYPE) ?? new List<SecretSlot>();

        private IList<SecretSlot> LocalHelloSlots =>
            HelloSlots.Where(s => _localHelloCredentials.Contains(Convert.ToBase64String(s.CredentialId))).ToList();

        private int SecurityKeyCount => _vault?.GetSecretSlots(Fido2Unlock.SLOT_TYPE).Count ?? 0;

        /// <summary>
        /// Refreshes all quick unlock controls (Windows Hello and security keys) from the
        /// page's current vault and password state.
        /// </summary>
        private void UpdateQuickUnlockControls()
        {
            bool passwordSet = PasswordSet;
            bool localHello = passwordSet && LocalHelloSlots.Count > 0;

            _helloCheckBox.Visible = _helloSupported || HelloSlots.Count > 0;
            _helloCheckBox.Enabled = passwordSet && (_helloSupported || localHello);
            _helloCheckBox.Checked = localHello;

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

        private async Task DetectHelloAsync()
        {
            var vault = _vault;
            bool supported = await WindowsHello.IsSupportedAsync();
            var localSlots = await WindowsHello.GetLocalSlotsAsync(vault);
            if (IsDisposed)
                return;

            _helloSupported = supported;
            foreach (var slot in localSlots)
                _localHelloCredentials.Add(Convert.ToBase64String(slot.CredentialId));

            UpdateQuickUnlockControls();
        }

        private async Task HelloCheckBoxClickedAsync()
        {
            if (_vault == null || _mainKey == null || _enrolling)
                return;

            // AutoCheck is off, so Checked is still the state before the click
            if (_helloCheckBox.Checked)
            {
                var removed = LocalHelloSlots;
                RemoveQuickUnlock(vault =>
                {
                    foreach (var slot in removed)
                        vault.RemoveSecretSlot(WindowsHello.SLOT_TYPE, slot.CredentialId);
                });
                return;
            }

            if (!ConfirmMainPassword())
                return;

            await RunEnrolmentAsync(async () =>
            {
                try
                {
                    string name = await WindowsHello.EnrollAsync(_vault, _mainKey);
                    if (name != null)
                    {
                        _createdHelloCredentials.Add(name);
                        _localHelloCredentials.Add(Convert.ToBase64String(Encoding.UTF8.GetBytes(name)));
                    }
                }
                catch (Exception ex)
                {
                    log.Warn("Windows Hello enrolment failed", ex);
                    ShowWarning(string.Format(UnlockStrings.Get("WINDOWS_HELLO_SETUP_FAILED"), ex.Message));
                }
            });
        }

        private async Task SecurityKeyCheckBoxClickedAsync()
        {
            if (_vault == null || _mainKey == null || _enrolling)
                return;

            // AutoCheck is off, so Checked is still the state before the click
            if (_securityKeyCheckBox.Checked)
            {
                RemoveQuickUnlock(vault => vault.RemoveSecretSlots(Fido2Unlock.SLOT_TYPE));
                return;
            }

            await EnrollSecurityKeyAsync();
        }

        private async Task EnrollSecurityKeyAsync()
        {
            if (_vault == null || _mainKey == null || _enrolling || !ConfirmMainPassword())
                return;

            await RunEnrolmentAsync(async () =>
            {
                try
                {
                    await SecurityKey.EnrollAsync(_vault, _mainKey, FindForm() ?? (IWin32Window)this);
                }
                catch (Exception ex)
                {
                    log.Warn("Security key enrolment failed", ex);
                    ShowWarning(string.Format(UnlockStrings.Get("FIDO2_SETUP_FAILED"), ex.Message));
                }
            });
        }

        /// <summary>
        /// Runs an enrolment with the page disabled and the dialog kept open, so nothing can
        /// change or save the vault while the enrolment is adding to it.
        /// </summary>
        private async Task RunEnrolmentAsync(Func<Task> enrol)
        {
            Form form = FindForm();
            _enrolling = true;
            Enabled = false;
            if (form != null)
                form.FormClosing += BlockClosingWhileEnrolling;

            try
            {
                await enrol();
            }
            finally
            {
                _enrolling = false;
                if (form != null)
                    form.FormClosing -= BlockClosingWhileEnrolling;

                if (!IsDisposed)
                {
                    Enabled = true;
                    UpdateQuickUnlockControls();
                }
            }
        }

        private void BlockClosingWhileEnrolling(object sender, FormClosingEventArgs e)
        {
            if (_enrolling && (e.CloseReason == CloseReason.UserClosing || e.CloseReason == CloseReason.None))
                e.Cancel = true;
        }

        /// <summary>
        /// Removes a quick unlock method and replaces the main key, protecting the new key with
        /// the main password only. Asks for the main password, and first for confirmation if
        /// other quick unlock methods will be removed with it.
        /// </summary>
        private void RemoveQuickUnlock(Action<MainKeyVault> remove)
        {
            var remaining = MainKeyVault.Deserialize(_vault.Serialize());
            remove(remaining);
            int others = remaining.SecretSlotCount;

            if (others > 0 && !ConfirmWarning(string.Format(UnlockStrings.Get("QUICK_UNLOCK_REMOVE_OTHERS"), others)))
                return;

            string password;
            using (var enterPassword = new EnterMainPasswordDialog(VerifyMainPassword))
            {
                if (enterPassword.ShowDialog(this) != DialogResult.OK)
                    return;
                password = enterPassword.Password;
            }

            ReplaceMainKey(password);
            _passwordConfirmed = true;
            UpdateQuickUnlockControls();
        }

        /// <summary>
        /// Replaces the vault with one holding a new main key protected only by
        /// <paramref name="password"/>. Saving re-encrypts the server list with the new key.
        /// </summary>
        private void ReplaceMainKey(string password)
        {
            Cursor.Current = Cursors.WaitCursor;
            try
            {
                _vault = MainKeyVault.CreateWithPassword(password, out _mainKey);
            }
            finally
            {
                Cursor.Current = Cursors.Default;
            }
        }

        #endregion

        private bool ConfirmMainPassword()
        {
            if (_passwordConfirmed)
                return true;

            using (var enterPassword = new EnterMainPasswordDialog(VerifyMainPassword))
                _passwordConfirmed = enterPassword.ShowDialog(this) == DialogResult.OK;

            return _passwordConfirmed;
        }

        private bool VerifyMainPassword(string password)
        {
            if (_vault == null || !_vault.TryUnlockWithPassword(password, out byte[] key))
                return false;

            Array.Clear(key, 0, key.Length);
            return true;
        }

        /// <summary>
        /// While the session is locked, asks whether to discard it before any change to how it
        /// is saved.
        /// </summary>
        /// <returns>True if the session is not locked or the user agreed to discard it</returns>
        private bool ConfirmDiscardLockedSession()
        {
            if (!_locked)
                return true;

            if (!ConfirmWarning(string.Format(UnlockStrings.Get("MAIN_PASSWORD_LOCKED_DISCARD"), BrandManager.BrandConsole)))
                return false;

            _locked = false;
            return true;
        }

        private bool ConfirmWarning(string message)
        {
            using (var dialog = new WarningDialog(message, ThreeButtonDialog.ButtonYes, ThreeButtonDialog.ButtonNo))
                return dialog.ShowDialog(this) == DialogResult.Yes;
        }

        private void ShowWarning(string message)
        {
            if (IsDisposed)
                return;

            using (var dialog = new WarningDialog(message))
                dialog.ShowDialog(this);
        }

        private void SaveEverything()
        {
            if (!Registry.AllowCredentialSave)
                return;

            _saved = true;

            if (_locked)
                return;

            string[] previousSlots = Properties.Settings.Default.MainKeySlots;
            byte[] previousKey = Program.MainKey;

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

                if (previousKey != null && !ReferenceEquals(previousKey, _mainKey))
                    Settings.ReencryptServerList(previousKey, _mainKey);

                Program.MainKey = _mainKey;
            }

            if (previousKey != null && !ReferenceEquals(previousKey, Program.MainKey))
                Array.Clear(previousKey, 0, previousKey.Length);

            if (SaveAllAfter)
                Settings.SaveServerList();

            DeleteRemovedHelloCredentials(previousSlots);
        }

        /// <summary>
        /// Deletes the Hello credentials the saved settings no longer refer to. The settings
        /// are written first, so a failed write never leaves them pointing at a deleted
        /// credential.
        /// </summary>
        private void DeleteRemovedHelloCredentials(string[] previousSlots)
        {
            bool hadHello = MainKeyVault.Deserialize(previousSlots)?.GetSecretSlots(WindowsHello.SLOT_TYPE).Count > 0;
            if (!hadHello && _createdHelloCredentials.Count == 0)
                return;

            if (!Settings.TrySaveSettings())
                return;

            // Fire and forget: deletion needs no prompt and failures are only logged
            _ = WindowsHello.DeleteRemovedCredentialsAsync(previousSlots, Properties.Settings.Default.MainKeySlots,
                _createdHelloCredentials.ToList());
        }

        #region Control event handlers

        private void changeMainPasswordButton_Click(object sender, EventArgs e)
        {
            using (var changePassword = new ChangeMainPasswordDialog(VerifyMainPassword))
            {
                if (changePassword.ShowDialog(this) != DialogResult.OK)
                    return;

                // With no other unlock methods to keep, the main key is replaced too, so the
                // old password cannot open the list saved from now on. Otherwise the key is
                // kept, so the other methods' slots stay valid.
                if (_vault.SecretSlotCount == 0)
                {
                    ReplaceMainKey(changePassword.NewPassword);
                }
                else
                {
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

                _passwordConfirmed = true;
            }
        }

        private void requireMainPasswordCheckBox_Click(object sender, EventArgs e)
        {
            // requireMainPasswordCheckBox.Checked was the state before the click
            // if previously checked, the user is trying to clear it => request authorization
            // if previously unchecked, the user is trying to set a password

            if (_locked)
            {
                if (ConfirmDiscardLockedSession())
                {
                    requireMainPasswordCheckBox.Checked = false;
                    changeMainPasswordButton.Enabled = false;
                }
            }
            else if (requireMainPasswordCheckBox.Checked)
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
                            ReplaceMainKey(setPassword.NewPassword);
                            _passwordConfirmed = true;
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

            if (_locked)
            {
                if (ConfirmDiscardLockedSession())
                {
                    saveStateCheckBox.Checked = false;
                    requireMainPasswordCheckBox.Checked = false;
                    changeMainPasswordButton.Enabled = false;
                    mainPasswordGroupBox.Enabled = false;
                }
            }
            else if (saveStateCheckBox.Checked && requireMainPasswordCheckBox.Checked)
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

            _mainKey = Program.MainKey;
            _vault = _mainKey != null ? MainKeyVault.Deserialize(Properties.Settings.Default.MainKeySlots) : null;
            if (_vault == null)
                _mainKey = null;

            var savedVault = MainKeyVault.Deserialize(Properties.Settings.Default.MainKeySlots);
            var serverList = Properties.Settings.Default.ServerList;
            _locked = allowCredSave && reqPass && Program.MainKey == null &&
                      (savedVault != null || serverList != null && serverList.Length > 0);

            _passwordConfirmed = false;
            _localHelloCredentials.Clear();

            if (_locked)
            {
                // Shown as saved and protected, which it still is; see ConfirmDiscardLockedSession
                saveStateCheckBox.Checked = true;
                mainPasswordGroupBox.Enabled = true;
                requireMainPasswordCheckBox.Checked = true;
                changeMainPasswordButton.Enabled = false;
            }
            else
            {
                saveStateCheckBox.Checked = saveSession && allowCredSave;
                mainPasswordGroupBox.Enabled = saveSession && allowCredSave;
                requireMainPasswordCheckBox.Checked = reqPass && _vault != null && allowCredSave;
                changeMainPasswordButton.Enabled = reqPass && _vault != null && allowCredSave;
            }

            UpdateQuickUnlockControls();
            _ = DetectHelloAsync();
        }

        public bool IsValidToSave(out Control control, out string invalidReason)
        {
            if (_enrolling)
            {
                control = this;
                invalidReason = UnlockStrings.Get("QUICK_UNLOCK_BUSY");
                return false;
            }

            control = null;
            invalidReason = null;
            return true;
        }

        public void ShowValidationMessages(Control control, string message)
        {
            if (!string.IsNullOrEmpty(message))
                ShowWarning(message);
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

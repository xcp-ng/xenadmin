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
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;


namespace XenAdmin.Dialogs.RestoreSession
{
    public partial class LoadSessionDialog : XenDialogBase
    {
        private static readonly log4net.ILog log = log4net.LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        private readonly IList<QuickUnlockMethod> _quickUnlockMethods;
        private readonly bool _startOnShown;
        private readonly List<Button> _quickUnlockButtons = new List<Button>();

        /// <summary>
        /// Cancelled when the dialog closes, so a quick unlock prompt does not outlive it.
        /// </summary>
        private readonly CancellationTokenSource _closing = new CancellationTokenSource();

        /// <param name="wrongPassword">Whether the previous attempt was a wrong password</param>
        /// <param name="quickUnlockMethods">Ways to unlock other than the password, each shown
        /// as a button while it is available.</param>
        /// <param name="autoStart">Whether to start the first available quick unlock method
        /// when the dialog opens</param>
        public LoadSessionDialog(bool wrongPassword = false, IList<QuickUnlockMethod> quickUnlockMethods = null, bool autoStart = false)
        {
            InitializeComponent();
            passwordFailure1.Visible = wrongPassword;

            _quickUnlockMethods = quickUnlockMethods ?? new QuickUnlockMethod[0];
            _startOnShown = autoStart;

            if (_quickUnlockMethods.Count > 0)
                AddQuickUnlockButtons();
        }

        internal override string HelpName => "LoadSessionDialog";

        public string Password => passBox.Text;

        /// <summary>
        /// The main key, if the session was unlocked with a quick unlock method rather than a password.
        /// </summary>
        public byte[] MainKey { get; private set; }

        /// <summary>
        /// The buttons sit in the empty bottom-left cell of the layout, beside OK and Cancel.
        /// </summary>
        private void AddQuickUnlockButtons()
        {
            var panel = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = false,
                Anchor = AnchorStyles.Bottom | AnchorStyles.Left,
                Margin = new Padding(0)
            };

            foreach (var method in _quickUnlockMethods)
            {
                var button = new Button
                {
                    AutoSize = true,
                    Margin = okButton.Margin,
                    Text = method.ButtonText,
                    UseVisualStyleBackColor = true,
                    Visible = method.IsAvailableAsync == null
                };
                button.Click += async (sender, e) => await QuickUnlockAsync(method, button);

                panel.Controls.Add(button);
                _quickUnlockButtons.Add(button);
            }

            tableLayoutPanel1.Controls.Add(panel, 0, 4);
            tableLayoutPanel1.SetColumnSpan(panel, 2);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);

            if (_quickUnlockMethods.Count > 0)
                BeginInvoke(new Action(async () => await ShowAvailableMethodsAsync()));
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _closing.Cancel();
            base.OnFormClosed(e);
        }

        /// <summary>
        /// Shows the buttons of the methods that can be used now, e.g. hiding Windows Hello
        /// in a remote desktop session, then starts the first one if asked to.
        /// </summary>
        private async Task ShowAvailableMethodsAsync()
        {
            try
            {
                int first = -1;
                for (int i = 0; i < _quickUnlockMethods.Count; i++)
                {
                    var method = _quickUnlockMethods[i];
                    bool available = method.IsAvailableAsync == null || await method.IsAvailableAsync();
                    if (IsDisposed)
                        return;

                    _quickUnlockButtons[i].Visible = available;
                    if (available && first < 0)
                        first = i;
                }

                if (_startOnShown && first >= 0)
                    await QuickUnlockAsync(_quickUnlockMethods[first], _quickUnlockButtons[first]);
            }
            catch (Exception ex)
            {
                log.Warn("Could not start quick unlock", ex);
            }
        }

        private async Task QuickUnlockAsync(QuickUnlockMethod method, Button button)
        {
            if (IsDisposed)
                return;

            foreach (var b in _quickUnlockButtons)
                b.Enabled = false;
            button.Text = method.WaitingText;

            try
            {
                byte[] mainKey = await method.Unlock(this, _closing.Token);
                if (IsDisposed)
                {
                    if (mainKey != null)
                        Array.Clear(mainKey, 0, mainKey.Length);
                    return;
                }

                if (mainKey != null)
                {
                    MainKey = mainKey;
                    DialogResult = DialogResult.OK;
                    return;
                }
            }
            catch (Exception ex)
            {
                log.Warn($"Quick unlock with '{method.ButtonText}' failed", ex);
                if (IsDisposed)
                    return;

                try
                {
                    using (var dlg = new WarningDialog(string.Format(method.FailedFormat, ex.Message)))
                        dlg.ShowDialog(this);
                }
                catch (Exception dialogError)
                {
                    log.Warn("Could not show the quick unlock failure", dialogError);
                }
            }

            if (IsDisposed)
                return;

            button.Text = method.ButtonText;
            foreach (var b in _quickUnlockButtons)
                b.Enabled = true;
            passBox.Focus();
        }

        private void passBox_TextChanged(object sender, EventArgs e)
        {
            passwordFailure1.Visible = false;
            okButton.Enabled = !string.IsNullOrEmpty(passBox.Text);
        }

        private void LoadSessionDialog_Load(object sender, EventArgs e)
        {
            if (Location.IsEmpty)
            {
                Screen s = Screen.FromControl(this);
                Location = new Point((s.Bounds.Width - Width) / 2, (s.Bounds.Height - Height) / 2);
            }
        }
    }

    /// <summary>
    /// A way to unlock the saved session without typing the password, such as Windows Hello
    /// or a security key.
    /// </summary>
    public sealed class QuickUnlockMethod
    {
        /// <param name="unlock">Recovers the main key, or returns null if the user cancelled or
        /// the token was cancelled; throws with a user-facing message on failure. Receives the
        /// dialog as owner window and a token cancelled when the dialog closes.</param>
        /// <param name="failedFormat">Message shown on failure; {0} is the exception message</param>
        /// <param name="isAvailableAsync">Whether the method can be used now, without prompting;
        /// null if it always can</param>
        public QuickUnlockMethod(string buttonText, string waitingText, string failedFormat,
            Func<IWin32Window, CancellationToken, Task<byte[]>> unlock, Func<Task<bool>> isAvailableAsync = null)
        {
            ButtonText = buttonText;
            WaitingText = waitingText;
            FailedFormat = failedFormat;
            Unlock = unlock;
            IsAvailableAsync = isAvailableAsync;
        }

        public string ButtonText { get; }
        public string WaitingText { get; }
        public string FailedFormat { get; }
        public Func<IWin32Window, CancellationToken, Task<byte[]>> Unlock { get; }
        public Func<Task<bool>> IsAvailableAsync { get; }
    }
}
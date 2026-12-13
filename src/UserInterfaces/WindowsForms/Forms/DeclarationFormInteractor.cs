#region License
/* 
 * Copyright (C) 1999-2026 Pavel Tomin.
 *
 * This program is free software; you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation; either version 2, or (at your option)
 * any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program; see the file COPYING.  If not, write to
 * the Free Software Foundation, 675 Mass Ave, Cambridge, MA 02139, USA.
 */
#endregion

using Reko.Core;
using Reko.Core.Collections;
using Reko.Core.Hll.C;
using Reko.Core.Output;
using Reko.Core.Serialization;
using Reko.Core.Services;
using Reko.Core.Types;
using Reko.Gui;
using Reko.Gui.Controls;
using Reko.Gui.Forms;
using Reko.Gui.Services;
using System;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;

namespace Reko.UserInterfaces.WindowsForms.Forms
{
    public class DeclarationFormInteractor
    {
        private IServiceProvider services;

        private IDeclarationForm declarationForm;
        private bool closing;

        private Program program;
        private Address? address;


        public DeclarationFormInteractor(IServiceProvider services)
        {
            this.services = services;
        }

        private void CreateDeclarationForm()
        {
            var dlgFactory = services.RequireService<IDialogFactory>();
            this.declarationForm = dlgFactory.CreateDeclarationForm();

            declarationForm.TextBox.LostFocus += text_LostFocus;
            declarationForm.TextBox.TextChanged += text_TextChanged;
            declarationForm.TextBox.KeyDown += text_KeyDown;
        }

        private string LabelText()
        {
            return address is null ? "<null>" : UserDeclarations.Hint(program, address.Value);
        }

        private async void text_KeyDown(object sender, Gui.Controls.KeyEventArgs e)
        {
            switch (e.KeyData)
            {
                case Keys.Enter:
                case Keys.Escape:
                    await SaveAndClose();
                    e.SuppressKeyPress = true;
                    e.Handled = true;
                    break;
            }
        }

        public void Show(Point location, Program program, Address address)
        {
            this.program = program;
            this.address = address;
            CreateDeclarationForm();
            declarationForm.HintText = LabelText();
            declarationForm.TextBox.Text = GetDeclarationText();
            declarationForm.ShowAt(location);
        }

        private string GetDeclarationText()
        {
            if (address is null)
                return null;
            return UserDeclarations.GetDeclaration(program, address.Value);
        }

        public void HideControls()
        {
            declarationForm.Hide();
            declarationForm.Dispose();
            declarationForm = null;
        }

        private async ValueTask SaveAndClose()
        {
            if (closing)
                return;
            closing = true;
            await ModifyDeclaration();
            HideControls();
            closing = false;
        }

        void text_TextChanged(object sender, EventArgs e)
        {
            EnableControls();
        }

        private async void text_LostFocus(object sender, EventArgs e)
        {
            await SaveAndClose();
        }

        private void EnableControls()
        {
            var valid = program is not null && program.Platform is not null && address is not null &&
                UserDeclarations.Parse(program, address.Value, declarationForm.TextBox.Text).Kind != DeclarationKind.Invalid;
            declarationForm.TextBox.ForeColor = valid ? SystemColors.ControlText : Color.Red;
        }

        private async ValueTask ModifyDeclaration()
        {
            if (address is null || program?.Platform is null)
                return;
            Address addr = address.Value;
            var declaration = UserDeclarations.Parse(program, addr, declarationForm.TextBox.Text);
            if (declaration.Kind == DeclarationKind.Invalid)
                return;
            if (UserDeclarations.Apply(program, addr, declaration))
            {
                var pAddr = new ProgramAddress(program, addr);
                await services.RequireService<ICommandFactory>().MarkProcedure(pAddr).DoAsync();
            }
        }
    }
}

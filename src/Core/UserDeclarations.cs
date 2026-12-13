#region License
/* 
 * Copyright (C) 1999-2026 John Källén.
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

using Reko.Core.Collections;
using Reko.Core.Hll.C;
using Reko.Core.Output;
using Reko.Core.Serialization;
using Reko.Core.Types;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Reko.Core
{
    /// <summary>
    /// The kind of declaration a user typed at an address.
    /// </summary>
    public enum DeclarationKind
    {
        /// <summary>The text is neither a declaration nor a name.</summary>
        Invalid,
        /// <summary>A C function declaration.</summary>
        Signature,
        /// <summary>A procedure name.</summary>
        Name,
        /// <summary>A C global variable declaration.</summary>
        Global,
    }

    /// <summary>
    /// A parsed user declaration.
    /// </summary>
    /// <param name="Kind">The kind of the declaration.</param>
    /// <param name="Text">The trimmed declaration text.</param>
    /// <param name="Name">The declared procedure or variable name.</param>
    /// <param name="Global">The parsed global variable, for <see cref="DeclarationKind.Global"/>.</param>
    public sealed record ParsedDeclaration(DeclarationKind Kind, string Text, string? Name, GlobalDataItem_v2? Global);

    /// <summary>
    /// Edits of user declarations, comments and block labels shared by all
    /// user interfaces.
    /// </summary>
    public static class UserDeclarations
    {
        /// <summary>
        /// Maps an address selected in a code or data listing to the address a
        /// declaration applies to: the entry of the procedure owning a code
        /// block, or the start of a typed data item.
        /// </summary>
        public static Address Anchor(Program program, Address address)
        {
            if (program.ImageMap.TryFindItem(address, out var item))
            {
                if (item is ImageMapBlock { Block.Procedure: { } procedure })
                    return procedure.EntryAddress;
                if (item.DataType is not UnknownType)
                    return item.Address;
            }
            return address;
        }

        /// <summary>
        /// Returns true if a procedure starts at <paramref name="address"/>,
        /// in which case only procedure declarations are accepted there.
        /// </summary>
        public static bool IsProcedure(Program program, Address address) =>
            program.Procedures.ContainsKey(address);

        /// <summary>
        /// Describes what may be declared at <paramref name="address"/>.
        /// </summary>
        public static string Hint(Program program, Address address) =>
            (IsProcedure(program, address)
                ? "Enter procedure declaration at the address "
                : "Enter procedure or global variable declaration at the address ") + address;

        /// <summary>
        /// Returns the current declaration at <paramref name="address"/>: the user's
        /// C signature, the procedure name, or the declaration of a typed global.
        /// </summary>
        public static string? GetDeclaration(Program program, Address address)
        {
            if (program.User.Procedures.TryGetValue(address, out var user) &&
                !string.IsNullOrEmpty(user.CSignature))
                return user.CSignature;
            if (program.Procedures.TryGetValue(address, out var procedure))
                return procedure.Name;
            if (program.ImageMap.TryFindItemExact(address, out var item) &&
                item.DataType is not UnknownType)
            {
                var text = new StringWriter();
                new CTypeReferenceFormatter(program.Platform, new TextFormatter(text))
                    .WriteDeclaration(item.DataType, item.Name ?? "<unnamed>");
                return text.ToString();
            }
            return null;
        }

        /// <summary>
        /// Parses a declaration typed at <paramref name="address"/>. Function
        /// declarations are preferred over names, and global variables are only
        /// accepted where no procedure starts.
        /// </summary>
        public static ParsedDeclaration Parse(Program program, Address address, string text)
        {
            var trimmed = text.Trim();
            var builder = new UserSignatureBuilder(program);
            if (TryParse(() => builder.ParseFunctionDeclaration(trimmed)) is { } signature)
                return new ParsedDeclaration(DeclarationKind.Signature, trimmed, signature.Name, null);
            if (UserSignatureBuilder.IsValidCIdentifier(trimmed))
                return new ParsedDeclaration(DeclarationKind.Name, trimmed, trimmed, null);
            if (!IsProcedure(program, address) &&
                TryParse(() => builder.ParseGlobalDeclaration(trimmed)) is { } global)
                return new ParsedDeclaration(DeclarationKind.Global, trimmed, global.Name, global);
            return new ParsedDeclaration(DeclarationKind.Invalid, trimmed, null, null);
        }

        private static T? TryParse<T>(Func<T?> parse) where T : class
        {
            try
            {
                return parse();
            }
            catch (Exception ex) when (ex is FormatException or InvalidOperationException or ApplicationException
                or NotSupportedException or NotImplementedException or KeyNotFoundException or IndexOutOfRangeException)
            {
                return null;
            }
        }

        /// <summary>
        /// Applies a parsed declaration to the user data of <paramref name="program"/>.
        /// </summary>
        /// <returns>True if a procedure was declared where none was known, so
        /// that the caller should scan it.</returns>
        public static bool Apply(Program program, Address address, ParsedDeclaration declaration)
        {
            switch (declaration.Kind)
            {
            case DeclarationKind.Signature:
            case DeclarationKind.Name:
                var name = declaration.Name!;
                program.Procedures.TryGetValue(address, out var procedure);
                if (declaration.Kind == DeclarationKind.Name && procedure?.Name == name)
                    return false;
                program.RemoveUserGlobal(address);
                var user = program.EnsureUserProcedure(address, name);
                user.Name = name;
                if (declaration.Kind == DeclarationKind.Signature)
                    user.CSignature = declaration.Text;
                if (procedure is null)
                    return true;
                procedure.Name = name;
                return false;
            case DeclarationKind.Global:
                program.User.Procedures.Remove(address);
                program.ModifyUserGlobal(program.Architecture, address, declaration.Global!.DataType!, declaration.Global.Name!);
                return false;
            default:
                throw new ArgumentException("The declaration is not valid.", nameof(declaration));
            }
        }

        /// <summary>
        /// Returns the user comment at <paramref name="address"/>.
        /// </summary>
        public static string? GetComment(Program program, Address address) =>
            program.User.Annotations[address];

        /// <summary>
        /// Sets the user comment at <paramref name="address"/>; a blank comment
        /// removes it.
        /// </summary>
        public static void SetComment(Program program, Address address, string? comment)
        {
            var text = comment?.Trim();
            program.User.Annotations[address] = string.IsNullOrEmpty(text) ? null : text;
        }

        /// <summary>
        /// Returns true if <paramref name="label"/> is a C identifier that no
        /// other block of the procedure uses as its identifier or label.
        /// </summary>
        public static bool IsBlockLabelAcceptable(Block block, string label) =>
            UserSignatureBuilder.IsValidCIdentifier(label) &&
            block.Procedure.ControlGraph.Blocks.All(other =>
                other == block || (other.Id != label && other.UserLabel != label));

        /// <summary>
        /// Sets or, given a blank label, removes the user label of <paramref name="block"/>.
        /// </summary>
        public static void SetBlockLabel(Program program, Block block, string? label)
        {
            var text = label?.Trim();
            if (string.IsNullOrEmpty(text))
            {
                block.UserLabel = null;
                program.User.BlockLabels.Remove(block.Id);
                return;
            }
            if (!IsBlockLabelAcceptable(block, text))
                throw new ArgumentException($"'{text}' is not an identifier or conflicts with an existing block label.", nameof(label));
            block.UserLabel = text;
            program.User.BlockLabels[block.Id] = text;
        }
    }
}

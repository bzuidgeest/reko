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

using Reko.Core.Types;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Reko.Core.Output
{
    /// <summary>
    /// A run of text written by a <see cref="StyledTextFormatter"/>.
    /// </summary>
    /// <param name="Text">The text of the span.</param>
    /// <param name="Style">The style of the span, or null for plain text. See
    /// the constants of <see cref="StyledTextFormatter"/>.</param>
    /// <param name="Tag">The object the span refers to: a <see cref="Procedure"/>,
    /// an <see cref="Address"/> or linear address for hyperlinks, a <see cref="Block"/>
    /// for labels and a <see cref="DataType"/> for types.</param>
    public sealed record StyledTextSpan(string Text, string? Style, object? Tag);

    /// <summary>
    /// A line written by a <see cref="StyledTextFormatter"/>.
    /// </summary>
    /// <param name="Tag">The object passed to <see cref="Formatter.Begin(object?)"/>
    /// for this line, typically the address of the statement.</param>
    /// <param name="Spans">The spans making up the line.</param>
    public sealed record StyledTextLine(object? Tag, IReadOnlyList<StyledTextSpan> Spans);

    /// <summary>
    /// A <see cref="Formatter"/> that captures its output as lines of styled
    /// spans, so that user interfaces can color and navigate rendered code.
    /// </summary>
    public class StyledTextFormatter : Formatter
    {
        /// <summary>Style of comments.</summary>
        public const string CommentStyle = "cmt";
        /// <summary>Style of hyperlinks.</summary>
        public const string LinkStyle = "link";
        /// <summary>Style of block labels.</summary>
        public const string LabelStyle = "label";
        /// <summary>Style of keywords.</summary>
        public const string KeywordStyle = "code-kw";
        /// <summary>Style of type names.</summary>
        public const string TypeStyle = "type";

        private readonly List<(object? Tag, List<StyledTextSpan> Spans)> lines = [];
        private List<StyledTextSpan>? currentLine;
        private object? currentLineTag;
        private StringBuilder? currentSpan;

        /// <summary>
        /// Returns the lines written so far.
        /// </summary>
        public IReadOnlyList<StyledTextLine> GetStyledLines() =>
            lines.Select(line => new StyledTextLine(line.Tag, line.Spans.ToArray())).ToArray();

        /// <inheritdoc/>
        public override void Begin(object? tag)
        {
            currentLineTag = tag;
        }

        /// <inheritdoc/>
        public override void Terminate()
        {
            FinishSpan();
            currentLine = null;
            currentLineTag = null;
        }

        /// <inheritdoc/>
        public override void Write(string s)
        {
            EnsureSpan().Append(s);
        }

        /// <inheritdoc/>
        public override Formatter Write(char ch)
        {
            EnsureSpan().Append(ch);
            return this;
        }

        /// <inheritdoc/>
        public override void Write(string format, params object[] arguments)
        {
            EnsureSpan().AppendFormat(format, arguments);
        }

        /// <inheritdoc/>
        public override void WriteComment(string comment)
        {
            WriteStyled(comment, CommentStyle, null);
        }

        /// <inheritdoc/>
        public override void WriteHyperlink(string text, object href)
        {
            WriteStyled(text, LinkStyle, href);
        }

        /// <inheritdoc/>
        public override void WriteLabel(string label, object block)
        {
            WriteStyled(label, LabelStyle, block);
        }

        /// <inheritdoc/>
        public override void WriteKeyword(string keyword)
        {
            WriteStyled(keyword, KeywordStyle, null);
        }

        /// <inheritdoc/>
        public override void WriteType(string typeName, DataType dt)
        {
            WriteStyled(typeName, TypeStyle, dt);
        }

        /// <inheritdoc/>
        public override void WriteLine()
        {
            FinishSpan();
            currentLine = null;
        }

        /// <inheritdoc/>
        public override void WriteLine(string s)
        {
            EnsureSpan().Append(s);
            FinishSpan();
            currentLine = null;
        }

        /// <inheritdoc/>
        public override void WriteLine(string format, params object[] arguments)
        {
            EnsureSpan().AppendFormat(format, arguments);
            FinishSpan();
            currentLine = null;
        }

        private void WriteStyled(string text, string style, object? tag)
        {
            FinishSpan();
            EnsureSpan().Append(text);
            FinishSpan(style, tag);
        }

        private void FinishSpan(string? style = null, object? tag = null)
        {
            if (currentLine is null)
                return;
            currentLine.Add(new StyledTextSpan(currentSpan?.ToString() ?? "", style, tag));
            currentSpan = null;
        }

        private StringBuilder EnsureSpan()
        {
            if (currentLine is null)
            {
                currentLine = [];
                lines.Add((currentLineTag, currentLine));
            }
            return currentSpan ??= new StringBuilder();
        }
    }
}

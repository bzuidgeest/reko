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

using Reko.Core.Output;
using Reko.Core.Types;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;

namespace Reko.Gui.TextViewing
{
    /// <summary>
    /// An implementation of <see cref="Formatter"/> formatter that renders
    /// text into a <see cref="ITextViewModel"/> that can be used with a TextView.
    /// </summary>
    /// <remarks>
    /// The styled output is captured by the shared <see cref="StyledTextFormatter"/>,
    /// which non-WinForms frontends use too; this class only maps it to text spans.
    /// </remarks>
    public sealed class TextSpanFormatter : StyledTextFormatter
    {
        private readonly TextSpanFactory factory;

        public TextSpanFormatter(TextSpanFactory factory)
        {
            Debug.Assert(factory is not null);
            this.factory = factory;
        }

        public LineSpan[] GetLines()
        {
            return GetStyledLines().Select((l, i) => new LineSpan(i, l.Tag, l.Spans.Select(CreateSpan).ToArray()))
                .ToArray();
        }

        private ITextSpan CreateSpan(StyledTextSpan styled)
        {
            var span = factory.CreateTextSpan(styled.Text, null);
            if (styled.Style is not null)
            {
                span.Style = styled.Style;
                span.Tag = styled.Tag;
            }
            return span;
        }

        public ITextViewModel GetModel()
        {
            return new TextSpanModel(GetLines());
        }

        private class TextSpanModel : ITextViewModel
        {
            private readonly LineSpan[] lines;
            private int position;

            public TextSpanModel(LineSpan[] lines)
            {
                this.lines = lines;
            }

            public int LineCount { get { return lines.Length; } }

            public int ComparePositions(object a, object b)
            {
                return ((int)a).CompareTo((int)b);
            }

            public object CurrentPosition { get { return position; } }

            public object StartPosition { get { return 0; } }

            public object EndPosition { get { return lines.Length; } }

            public int MoveToLine(object position, int offset)
            {
                int orig = (int)position;
                this.position = orig + offset;
                if (this.position < 0)
                    this.position = 0;
                if (this.position >= lines.Length)
                    this.position = lines.Length;
                return this.position - orig;
            }

            public LineSpan[] GetLineSpans(int count)
            {
                int p = (int)position;
                int c = Math.Min(count, lines.Length - p);
                if (c <= 0)
                    return Array.Empty<LineSpan>();
                var spans = new LineSpan[c];
                for (int i = 0; i < c; ++i)
                {
                    spans[i] = lines[p+i];
                }
                position = p + c;
                return spans;
            }

            public (int, int) GetPositionAsFraction()
            {
                return ((int)position, lines.Length);
            }

            public void SetPositionAsFraction(int numer, int denom)
            {
                position = (int) (Math.BigMul(numer, lines.Length) / denom);
            }
        }
    }
}

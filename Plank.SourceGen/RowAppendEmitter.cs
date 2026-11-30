using System;
using System.Text;

namespace Plank.SourceGen;

/// <summary>Shared batch-append plumbing for flat and nested generated pipeline writers.</summary>
/// <remarks>
/// Append stores a step of rows property by property, then commits the step at once. A step never crosses
/// the slot's capacity or a fixed row-group cutoff; for variable-width rows it is measured after it is stored,
/// and the rows past the one that reaches the row-group target are cleared and stored again in the next slot.
/// The resulting rows and row-group boundaries are the same as assigning the rows one by one.
/// </remarks>
static class RowAppendEmitter
{
    internal const string StoreRowsName = "StoreRows";

    /// <summary>Emits the writer's public Append method.</summary>
    /// <param name="fixedSizeExpression">The generated fixed row size, used by variable-width writers.</param>
    public static void AppendWriterMethod(StringBuilder builder, GeneratedMemberNames names, string rowTypeName,
        bool isFixed, string fixedSizeExpression)
    {
        var rowsPerGroup = names.Helper("_rowsPerGroup");
        var rowPending = names.Helper("_rowPending");
        builder.AppendLine("        /// <summary>Appends rows, copying the properties of each one into the column buffers.</summary>");
        builder.AppendLine("        /// <param name=\"rows\">The rows to write. Each row is read once, property by property, and is not retained; binary values are referenced until their row group is written.</param>");
        builder.AppendLine("        /// <remarks>The rows are committed when this method returns: unlike a row from GetRow or a cursor, the last one is not pending. A row the writer or a cursor was assigning is committed first. A null row is rejected before anything is stored. Do not call this after the writer or one of its row setters has thrown, and if this method throws for any other reason, the file is dead: dispose the writer.</remarks>");
        builder.Append("        public void Append(global::System.ReadOnlySpan<").Append(rowTypeName).AppendLine("> rows)");
        builder.AppendLine("        {");
        // Reject a null row before storing anything; this checks references only, without reading the rows.
        builder.AppendLine("            for (var i = 0; i < rows.Length; i++)");
        builder.AppendLine("            {");
        builder.AppendLine("                if (rows[i] is null)");
        builder.AppendLine("                    throw new global::System.ArgumentException(\"Row \" + i.ToString(global::System.Globalization.CultureInfo.InvariantCulture) + \" is null.\", nameof(rows));");
        builder.AppendLine("            }");
        builder.AppendLine("            var slot = GetSlotForRow();");
        builder.AppendLine("            if (" + rowPending + ")");
        builder.AppendLine("            {");
        if (isFixed)
            builder.AppendLine("                slot = CommitFixedRow(slot, " + rowsPerGroup + ");");
        else
            builder.Append("                slot = CommitVariableRow(slot, slot.GetRowSize(").Append(fixedSizeExpression).AppendLine("));");
        builder.AppendLine("                " + rowPending + " = false;");
        builder.AppendLine("            }");
        builder.AppendLine("            while (!rows.IsEmpty)");
        builder.AppendLine("            {");
        builder.AppendLine("                var start = slot.GetCursorIndex();");
        if (isFixed)
        {
            builder.AppendLine("                var count = GetFixedAppendRowCount(slot, rows.Length, " + rowsPerGroup + ");");
            builder.AppendLine("                slot." + StoreRowsName + "(rows.Slice(0, count), start);");
            builder.AppendLine("                slot = CommitFixedRows(slot, count, " + rowsPerGroup + ");");
            builder.AppendLine("                rows = rows.Slice(count);");
        }
        else
        {
            builder.AppendLine("                var count = GetVariableAppendRowCount(slot, rows.Length);");
            builder.AppendLine("                slot." + StoreRowsName + "(rows.Slice(0, count), start);");
            builder.AppendLine("                var budget = RemainingRowGroupBytes;");
            builder.AppendLine("                var size = 0UL;");
            builder.AppendLine("                var committed = 0;");
            // The row that reaches the row-group target is the last one of its slot, as when rows are committed one by one.
            builder.AppendLine("                while (committed < count)");
            builder.AppendLine("                {");
            builder.Append("                    size = checked(size + slot.GetRowSize(").Append(fixedSizeExpression).AppendLine(", start + committed));");
            builder.AppendLine("                    committed++;");
            builder.AppendLine("                    if (size >= budget)");
            builder.AppendLine("                        break;");
            builder.AppendLine("                }");
            builder.AppendLine("                if (committed < count)");
            builder.AppendLine("                    DiscardStoredRows(slot, start + committed, count - committed);");
            builder.AppendLine("                slot = CommitVariableRows(slot, committed, size);");
            builder.AppendLine("                rows = rows.Slice(committed);");
        }
        builder.AppendLine("            }");
        builder.AppendLine("        }");
    }

    /// <summary>Emits the slot method that stores a step of rows from <c>start</c>, one property at a time.</summary>
    /// <param name="appendStores">Emits the per-property loops over <c>rows</c>, storing row <c>i</c> at <c>start + i</c>.</param>
    public static void AppendStoreRows(StringBuilder builder, string rowTypeName, Action appendStores)
    {
        builder.AppendLine();
        builder.AppendLine("        /// <summary>Stores rows from <paramref name=\"start\"/>; the caller has checked that they fit.</summary>");
        builder.Append("        internal void ").Append(StoreRowsName).Append("(global::System.ReadOnlySpan<").Append(rowTypeName)
            .AppendLine("> rows, int start)");
        builder.AppendLine("        {");
        appendStores();
        builder.AppendLine("        }");
    }

    /// <summary>
    /// Emits a loop that runs <paramref name="appendBody"/> for every row, with <c>row</c> bound to it. Each array in
    /// <paramref name="arrays"/> is bound once before the loop to a ref <c>d0</c>, <c>d1</c>, ... at row <c>start</c>;
    /// store row <c>i</c> through <see cref="StoreElement"/>.
    /// </summary>
    public static void AppendLoop(StringBuilder builder, string[] arrays, Action<string> appendBody)
    {
        builder.AppendLine("            {");
        for (var i = 0; i < arrays.Length; i++)
            builder.Append("                ref var d").Append(i)
                .Append(" = ref global::System.Runtime.CompilerServices.Unsafe.Add(ref global::System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(")
                .Append(arrays[i]).AppendLine("), start);");
        builder.AppendLine("                for (var i = 0; i < rows.Length; i++)");
        builder.AppendLine("                {");
        builder.AppendLine("                    var row = rows[i];");
        appendBody("                    ");
        builder.AppendLine("                }");
        builder.AppendLine("            }");
    }

    /// <summary>The element of row <c>i</c> through the ref bound to the <paramref name="arrayIndex"/>th array of <see cref="AppendLoop"/>.</summary>
    public static string StoreElement(int arrayIndex)
        => $"global::System.Runtime.CompilerServices.Unsafe.Add(ref d{arrayIndex}, i)";
}

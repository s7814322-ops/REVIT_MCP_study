import assert from "node:assert/strict";
import test from "node:test";
import { registerRevitTools } from "../build/tools/index.js";
import { executeRevitTool } from "../build/tools/revit-tools.js";

test("Abby full profile exposes and forwards all eleven integrated tools", async () => {
  const previous = process.env.MCP_PROFILE;
  try {
    process.env.MCP_PROFILE = "full";
    const names = registerRevitTools().map(tool => tool.name);
    assert.equal(new Set(names).size, names.length);
    for (const name of [
      "adjust_wall_tops_to_structure", "audit_dwg_import", "batch_replace_text",
      "create_beams_between_columns", "create_floors_from_beams", "create_wall_outline_area",
      "export_dwg_size_table", "join_element_geometry", "pick_elements", "pick_points",
      "renumber_opening_type_marks",
    ]) {
      assert.ok(names.includes(name), name);
      const result = await executeRevitTool(name, { dryRun: true }, {
        async sendCommand(command, args, timeout) {
          assert.equal(command, name);
          assert.deepEqual(args, { dryRun: true });
          assert.ok(timeout >= 300000);
          return { success: true, data: name };
        },
      });
      assert.equal(result, name);
    }
  } finally {
    if (previous === undefined) delete process.env.MCP_PROFILE;
    else process.env.MCP_PROFILE = previous;
  }
});

import assert from 'node:assert/strict';import test from 'node:test';
import {registerRevitTools} from '../build/tools/index.js';import {executeRevitTool} from '../build/tools/revit-tools.js';
test('ramp requires a floor and either a path with elevations or a landing, and defaults to preview',()=>{const t=registerRevitTools().find(t=>t.name==='shape_floor_ramp');assert.deepEqual(t.inputSchema.required,['floorId']);
 assert.deepEqual(t.inputSchema.anyOf,[
   {required:['pathElementIds','lowElevationMm','highElevationMm']},
   {required:['landingWallIds','connectionFloorIds']},
 ]);
 assert.equal(t.inputSchema.properties.dryRun.default,true);assert.equal(t.inputSchema.properties.apply.default,false);assert.equal(t.annotations.readOnlyHint,false);});
test('ramp bridge preserves station settings and rollback diagnostics',async()=>{const args={floorId:1,pathElementIds:[2,3],lowElevationMm:-7350,highElevationMm:-3850,spacingMm:1000,apply:true,dryRun:false,previewToken:'test'};const r=await executeRevitTool('shape_floor_ramp',args,{async sendCommand(name,payload,timeout){assert.equal(name,'shape_floor_ramp');assert.deepEqual(payload,args);assert.equal(timeout,120000);return {success:true,data:{Success:false,Committed:false,ModifiedVertices:0,Error:'Vertex elevation readback failed.'}};}});assert.equal(r.Committed,false);assert.equal(r.ModifiedVertices,0);assert.match(r.Error,/readback/);});

#[compute]
#version 450
#include "res://addons/glome/Shaders/glome_abi.glslinc"
#include "res://addons/glome/Shaders/glome_camera.glslinc"
#define GLOME_GROUND_HOLE(x) ((x).w < 0.1 || (x).y > 0.02)
#include "res://addons/glome/Shaders/glome_intersections.glslinc"

void main() {
    int i = int(gl_GlobalInvocationID.x);
    if (gl_GlobalInvocationID.y != 0u || i >= camera.dims.w) return;
    vec4 p = probes[i].p, d = probes[i].d;
    Hit h = trace_primary(p,d);
    write_probe(i,h);
    if (h.kind == 1) probes[i].p = ground_normal(normalize(p*cos(h.t) + d*sin(h.t)));
}

// Compiled by the build after a surface shader, only to learn which of the hooks the file defines: one
// it has not is an undefined identifier here.
void surfaceProbeDisplace(inout SurfaceVertex v)
{
    displace(v);
}

void surfaceProbeReproject(SurfaceInput input, inout SurfaceHistory history)
{
    reproject(input, history);
}

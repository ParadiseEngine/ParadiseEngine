// The PBR shader API's version: which names of these headers a game shader may rely on is listed,
// with what each version changed, in Shaders/SHADER_API.md. A game shader can test it with
// #if PARADISE_PBR_SHADER_API >= 2. Every program that includes material.slang records it in its
// reflection (the ShaderApi attribute on `material`), and PbrRenderer.RegisterMaterialProgram
// refuses a program compiled against another version; PbrShaderApi.Version is its C# twin.
#ifndef PARADISE_PBR_SHADER_API_SLANG
#define PARADISE_PBR_SHADER_API_SLANG

#define PARADISE_PBR_SHADER_API 3

// Reflected on the parameter it marks as userAttribs, which ShaderProgramLoader reads into
// ShaderProgramDesc.ShaderApis. A front-end attribute: it changes no generated code.
[__AttributeUsage(_AttributeTargets.Var)]
struct ShaderApiAttribute
{
    string api;
    int version;
};

#endif // PARADISE_PBR_SHADER_API_SLANG

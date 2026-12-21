#ifndef PARADISE_MATERIAL_PARAMETERS_SLANG
#define PARADISE_MATERIAL_PARAMETERS_SLANG

// Annotations on a custom program's own uniform fields, which the generated parameters type reads (#556):
//   [Range(0, 1)] float flow;            the property refuses a value outside the range
//   [Default3(1, 0.3, 0.1)] float3 tint; the type starts with this value
// Slang reflects user attributes but not field initializers, so a default is an attribute with one argument a
// component: Default for a scalar, Default2 to Default4 for a vector. They annotate a block's own fields only.

[__AttributeUsage(_AttributeTargets.Var)]
struct RangeAttribute
{
    float minimum;
    float maximum;
};

[__AttributeUsage(_AttributeTargets.Var)]
struct DefaultAttribute
{
    float x;
};

[__AttributeUsage(_AttributeTargets.Var)]
struct Default2Attribute
{
    float x;
    float y;
};

[__AttributeUsage(_AttributeTargets.Var)]
struct Default3Attribute
{
    float x;
    float y;
    float z;
};

[__AttributeUsage(_AttributeTargets.Var)]
struct Default4Attribute
{
    float x;
    float y;
    float z;
    float w;
};

#endif

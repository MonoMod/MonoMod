using Mono.Cecil;
using System;
using System.Linq;
using System.Reflection;

namespace MonoMod.Utils
{
    public static partial class Extensions
    {

        /// <summary>
        /// Check if the signatures of a given System.Reflection and Mono.Cecil member reference match.
        /// </summary>
        /// <param name="minfo">The System.Reflection member reference.</param>
        /// <param name="mref">The Mono.Cecil member reference.</param>
        /// <returns>True if both references share the same signature, false otherwise.</returns>
        public static bool Is(this MemberInfo? minfo, MemberReference? mref)
            => mref.Is(minfo);
        /// <summary>
        /// Check if the signatures of a given System.Reflection and Mono.Cecil member reference match.
        /// </summary>
        /// <param name="mref">The Mono.Cecil member reference.</param>
        /// <param name="minfo">The System.Reflection member reference.</param>
        /// <returns>True if both references share the same signature, false otherwise.</returns>
        public static bool Is(this MemberReference? mref, MemberInfo? minfo)
        {
            if (mref is null)
                return false;
            if (minfo is null)
                return false;

            var mrefDecl = mref.DeclaringType;
            if (mrefDecl?.FullName == "<Module>")
                mrefDecl = null;

            if (mref is GenericParameter genParamRef)
            {
                if (minfo is not Type _genParamInfo)
                    return false;

                var genParamInfo = _genParamInfo.UnderlyingSystemType;
                if (!genParamInfo.IsGenericParameter)
                {
                    if (genParamRef.Owner is IGenericInstance genParamRefOwner)
                        return genParamRefOwner.GenericArguments[genParamRef.Position].Is(genParamInfo);
                    else
                        return false;
                }

                // Don't check owner as it introduces a circular check.
                /*
                if (!(genParamRef.Owner as MemberReference).Is(genParamInfo.DeclaringMethod ?? (System.Reflection.MemberInfo) genParamInfo.DeclaringType))
                    return false;
                */
                return genParamRef.Position == genParamInfo.GenericParameterPosition;
            }

            if ((minfo switch
            {
                Type _mtype => _mtype.UnderlyingSystemType,
                _ => minfo,
            }).DeclaringType is { } declType)
            {
                if (mrefDecl == null)
                    return false;

                if (minfo is Type)
                {
                    // Note: type.DeclaringType is supposed to == type.DeclaringType.GetGenericTypeDefinition()
                    // For whatever reason, old versions of mono (f.e. shipped with Unity 5.0.3) break this,
                    // requiring us to call .GetGenericTypeDefinition() manually instead.
                    if (declType.IsGenericType && !declType.IsGenericTypeDefinition)
                        declType = declType.GetGenericTypeDefinition();
                }

                if (!mrefDecl.Is(declType))
                    return false;

            }
            else if (mrefDecl != null)
                return false;

            // Note: This doesn't work for TypeSpecification, as the reflection-side type.Name changes with some modifiers (f.e. IsArray).
            if (mref is not TypeSpecification && mref.Name != minfo.Name)
                return false;

            if (mref is TypeReference typeRef)
            {
                if (minfo is not Type typeInfo)
                    return false;

                if (ModifierHelper.Supported)
                {
                    var reflModreq = ModifierHelper.GetRequiredCustomModifiers(typeInfo).ToList();
                    var reflModopt = ModifierHelper.GetOptionalCustomModifiers(typeInfo).ToList();

                    while (reflModopt.Count > 0 || reflModreq.Count > 0 || typeRef is OptionalModifierType or RequiredModifierType)
                    {
                        var (cont, modifier, elem, list) = typeRef switch
                        {
                            OptionalModifierType modopt => (true, modopt.ModifierType, modopt.ElementType, reflModopt),
                            RequiredModifierType modreq => (true, modreq.ModifierType, modreq.ElementType, reflModreq),
                            _ => default!,
                        };
                        if (!cont)
                        {
                            return false;
                        }
                        if (list.FindLastIndex(modifier.Is) is >= 0 and var at)
                        {
                            list.RemoveAt(at);
                        }
                        else
                        {
                            return false;
                        }
                        mref = typeRef = elem;
                    }
                }
                else
                {
                    while (typeRef switch
                    {
                        OptionalModifierType modopt => modopt.ElementType,
                        RequiredModifierType modreq => modreq.ElementType,
                        _ => null,
                    } is { } r)
                    {
                        mref = typeRef = r;
                    }
                }
                // get modified type underlying type
                minfo = typeInfo = typeInfo.UnderlyingSystemType;

                if (typeInfo.IsGenericParameter)
                    return false;

                if (mref is GenericInstanceType genTypeRef)
                {
                    if (!typeInfo.IsGenericType)
                        return false;

                    var gparamRefs = genTypeRef.GenericArguments;
                    var gparamInfos = typeInfo.GetGenericArguments();
                    if (gparamRefs.Count != gparamInfos.Length)
                        return false;

                    for (var i = 0; i < gparamRefs.Count; i++)
                    {
                        if (!gparamRefs[i].Is(gparamInfos[i]))
                            return false;
                    }

                    return genTypeRef.ElementType.Is(typeInfo.GetGenericTypeDefinition());

                }
                else if (typeRef.HasGenericParameters)
                {
                    if (!typeInfo.IsGenericType)
                        return false;

                    var gparamRefs = typeRef.GenericParameters;
                    var gparamInfos = typeInfo.GetGenericArguments();
                    if (gparamRefs.Count != gparamInfos.Length)
                        return false;

                    for (var i = 0; i < gparamRefs.Count; i++)
                    {
                        if (!gparamRefs[i].Is(gparamInfos[i]))
                            return false;
                    }

                }
                else if (typeInfo.IsGenericType)
                    return false;

                if (mref is ArrayType arrayTypeRef)
                {
                    if (!typeInfo.IsArray)
                        return false;

                    return arrayTypeRef.Dimensions.Count == typeInfo.GetArrayRank() && arrayTypeRef.ElementType.Is(typeInfo.GetElementType());
                }

                if (mref is ByReferenceType byRefTypeRef)
                {
                    if (!typeInfo.IsByRef)
                        return false;

                    return byRefTypeRef.ElementType.Is(typeInfo.GetElementType());
                }

                if (mref is PointerType ptrTypeRef)
                {
                    if (!typeInfo.IsPointer)
                        return false;

                    return ptrTypeRef.ElementType.Is(typeInfo.GetElementType());
                }

                if (mref is TypeSpecification typeSpecRef)
                    // Note: There are TypeSpecifications which map to non-ElementType-y reflection Types.
                    return typeSpecRef.ElementType.Is(typeInfo.HasElementType ? typeInfo.GetElementType() : typeInfo);

                // DeclaringType was already checked before.
                // Avoid converting nested type separators between + (.NET) and / (cecil)
                if (mrefDecl != null)
                    return mref.Name == typeInfo.Name;
                return mref.FullName == typeInfo.FullName?.Replace("+", "/", StringComparison.Ordinal);

            }
            else if (minfo is Type)
                return false;

            if (mref is MethodReference methodRef)
            {
                if (minfo is not MethodBase methodInfo)
                    return false;

                var paramRefs = methodRef.Parameters;
                var paramInfos = methodInfo.GetParameters();
                if (paramRefs.Count != paramInfos.Length)
                    return false;

                if (mref is GenericInstanceMethod genMethodRef)
                {
                    if (!methodInfo.IsGenericMethod)
                        return false;

                    var gparamRefs = genMethodRef.GenericArguments;
                    var gparamInfos = methodInfo.GetGenericArguments();
                    if (gparamRefs.Count != gparamInfos.Length)
                        return false;

                    for (var i = 0; i < gparamRefs.Count; i++)
                    {
                        if (!gparamRefs[i].Is(gparamInfos[i]))
                            return false;
                    }

                    return genMethodRef.ElementMethod.Is((methodInfo as System.Reflection.MethodInfo)?.GetGenericMethodDefinition() ?? methodInfo);

                }
                else if (methodRef.HasGenericParameters)
                {
                    if (!methodInfo.IsGenericMethod)
                        return false;

                    var gparamRefs = methodRef.GenericParameters;
                    var gparamInfos = methodInfo.GetGenericArguments();
                    if (gparamRefs.Count != gparamInfos.Length)
                        return false;

                    for (var i = 0; i < gparamRefs.Count; i++)
                    {
                        if (!gparamRefs[i].Is(gparamInfos[i]))
                            return false;
                    }

                }
                else if (methodInfo.IsGenericMethod)
                    return false;

                Relinker? resolver = null;
                resolver = (paramMemberRef, ctx) => paramMemberRef is TypeReference paramTypeRef ? ResolveParameter(paramTypeRef) : paramMemberRef;
                TypeReference ResolveParameter(TypeReference paramTypeRef)
                {
                    if (paramTypeRef is GenericParameter paramGenParamTypeRef)
                    {
                        if (paramGenParamTypeRef.Owner is MethodReference && methodRef is GenericInstanceMethod paramGenMethodRef)
                            return paramGenMethodRef.GenericArguments[paramGenParamTypeRef.Position];

                        if (paramGenParamTypeRef.Owner is TypeReference paramGenParamTypeRefOwnerType && methodRef.DeclaringType is GenericInstanceType genTypeRefRef &&
                            paramGenParamTypeRefOwnerType.FullName == genTypeRefRef.ElementType.FullName) // This is to prevent List<Tuple<...>> checks from incorrectly checking Tuple's args in List.
                            return genTypeRefRef.GenericArguments[paramGenParamTypeRef.Position];

                        return paramTypeRef;
                    }

                    if (paramTypeRef == methodRef.DeclaringType.GetElementType())
                        return methodRef.DeclaringType;

                    return paramTypeRef;
                }

                var retType = (methodInfo as System.Reflection.MethodInfo)?.ReturnParameter.TryGetModifiedType() ?? typeof(void);
                if (!methodRef.ReturnType.Relink(resolver, null).Is(retType) &&
                    !methodRef.ReturnType.Is(retType))
                    return false;

                for (var i = 0; i < paramRefs.Count; i++)
                {
                    var paramType = paramInfos[i].TryGetModifiedType();
                    if (!paramRefs[i].ParameterType.Relink(resolver, null).Is(paramType) &&
                        !paramRefs[i].ParameterType.Is(paramType))
                        return false;
                }

                return true;

            }
            else if (minfo is MethodInfo)
                return false;

            if (mref is FieldReference fieldRef)
            {
                if (minfo is not FieldInfo fieldInfo)
                    return false;

                // Field names are not unique; their declaring type and field type form the signature.
                // Imported references use the field definition's open generic signature, so compare
                // against the definition rather than its substituted type on a constructed owner.
                var fieldDeclaringType = fieldInfo.DeclaringType;
                if (fieldDeclaringType is not null &&
                    fieldDeclaringType.IsGenericType &&
                    !fieldDeclaringType.IsGenericTypeDefinition)
                {
                    fieldInfo = fieldInfo.Module.ResolveField(fieldInfo.MetadataToken)!;
                }

                return fieldRef.FieldType.Is(fieldInfo.TryGetModifiedType());
            }
            else if (minfo is FieldInfo)
                return false;

            if (mref is PropertyReference != minfo is PropertyInfo)
                return false;

            if (mref is EventReference != minfo is EventInfo)
                return false;

            return true;
        }

    }
}

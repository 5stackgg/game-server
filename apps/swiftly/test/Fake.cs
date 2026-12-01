using System.Reflection;
using System.Reflection.Emit;

// Any of SwiftlyS2's interfaces with nothing behind it, the engine's own types
// included: those have static members and ref returns a DispatchProxy can't make.
// A property reads back what was put in Values, or in its ref, and every other
// call goes to On.
public class Fake
{
    private static readonly ModuleBuilder Module = AssemblyBuilder
        .DefineDynamicAssembly(new AssemblyName("FiveStack.Fakes"), AssemblyBuilderAccess.Run)
        .DefineDynamicModule("FiveStack.Fakes");

    private static readonly Dictionary<Type, Type> Made = new();

    public readonly Dictionary<string, object?> Values = new();

    public Func<string, object?[], object?>? On;

    public static T Of<T>(Action<Fake>? setUp = null)
        where T : class
    {
        lock (Made)
        {
            if (!Made.TryGetValue(typeof(T), out Type? type))
            {
                type = Make(typeof(T));
                Made[typeof(T)] = type;
            }

            object fake = Activator.CreateInstance(type)!;
            setUp?.Invoke((Fake)fake);

            return (T)fake;
        }
    }

    public static Fake From(object fake)
    {
        return (Fake)fake;
    }

    public T Ref<T>(string property)
    {
        return (T)GetType().GetField(property)!.GetValue(this)!;
    }

    public void SetRef(string property, object value)
    {
        GetType().GetField(property)!.SetValue(this, value);
    }

    public object? Call(string name, object?[] args)
    {
        if (On?.Invoke(name, args) is object answer)
        {
            return answer;
        }

        if (name.StartsWith("get_"))
        {
            return Values.GetValueOrDefault(name[4..]);
        }

        if (name.StartsWith("set_"))
        {
            Values[name[4..]] = args[^1];
        }

        return null;
    }

    public static T Cast<T>(object? value)
    {
        return value is T typed ? typed : default!;
    }

    private static Type Make(Type contract)
    {
        TypeBuilder type = Module.DefineType(
            $"Fake{Made.Count}{contract.Name}",
            TypeAttributes.Public | TypeAttributes.Class,
            typeof(Fake)
        );
        type.DefineDefaultConstructor(MethodAttributes.Public);

        Dictionary<string, FieldBuilder> refs = new();
        int count = 0;

        foreach (Type implemented in contract.GetInterfaces().Prepend(contract))
        {
            type.AddInterfaceImplementation(implemented);

            foreach (
                MethodInfo method in implemented
                    .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    .Where(method => method.IsAbstract)
            )
            {
                Implement(type, method, refs, count++);
            }
        }

        return type.CreateType();
    }

    private static void Implement(
        TypeBuilder type,
        MethodInfo method,
        Dictionary<string, FieldBuilder> refs,
        int index
    )
    {
        ParameterInfo[] parameters = method.GetParameters();
        MethodBuilder made = type.DefineMethod(
            $"{index}{method.Name}",
            MethodAttributes.Public
                | MethodAttributes.Virtual
                | MethodAttributes.NewSlot
                | MethodAttributes.Final
                | MethodAttributes.HideBySig,
            CallingConventions.HasThis
        );

        Type[] generics = [];

        if (method.IsGenericMethodDefinition)
        {
            Type[] declared = method.GetGenericArguments();
            GenericTypeParameterBuilder[] defined = made.DefineGenericParameters(
                declared.Select(generic => generic.Name).ToArray()
            );
            generics = defined;

            for (int at = 0; at < declared.Length; at++)
            {
                Type[] constraints = declared[at].GetGenericParameterConstraints();

                defined[at].SetGenericParameterAttributes(declared[at].GenericParameterAttributes);
                defined[at]
                    .SetInterfaceConstraints(
                        constraints
                            .Where(constraint => constraint.IsInterface)
                            .Select(constraint => Map(constraint, generics))
                            .ToArray()
                    );

                if (constraints.FirstOrDefault(constraint => !constraint.IsInterface) is Type parent)
                {
                    defined[at].SetBaseTypeConstraint(Map(parent, generics));
                }
            }
        }

        Type returns = Map(method.ReturnType, generics);

        made.SetSignature(
            returns,
            method.ReturnParameter.GetRequiredCustomModifiers(),
            method.ReturnParameter.GetOptionalCustomModifiers(),
            parameters.Select(parameter => Map(parameter.ParameterType, generics)).ToArray(),
            parameters.Select(parameter => parameter.GetRequiredCustomModifiers()).ToArray(),
            parameters.Select(parameter => parameter.GetOptionalCustomModifiers()).ToArray()
        );

        ILGenerator il = made.GetILGenerator();

        if (method.ReturnType.IsByRef)
        {
            string name = method.Name.StartsWith("get_") ? method.Name[4..] : method.Name;

            if (!refs.TryGetValue(name, out FieldBuilder? field))
            {
                field = type.DefineField(
                    name,
                    method.ReturnType.GetElementType()!,
                    FieldAttributes.Public
                );
                refs[name] = field;
            }

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldflda, field);
            il.Emit(OpCodes.Ret);
        }
        else if (method.IsGenericMethodDefinition)
        {
            if (returns != typeof(void))
            {
                il.Emit(OpCodes.Ldloc, il.DeclareLocal(returns));
            }

            il.Emit(OpCodes.Ret);
        }
        else
        {
            Forward(il, method, parameters);
        }

        type.DefineMethodOverride(made, method);
    }

    private static void Forward(ILGenerator il, MethodInfo method, ParameterInfo[] parameters)
    {
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, method.Name);
        il.Emit(OpCodes.Ldc_I4, parameters.Length);
        il.Emit(OpCodes.Newarr, typeof(object));

        for (int at = 0; at < parameters.Length; at++)
        {
            Type parameter = parameters[at].ParameterType;

            if (parameter.IsByRef || parameter.IsByRefLike || parameter.IsPointer)
            {
                continue;
            }

            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4, at);
            il.Emit(OpCodes.Ldarg, at + 1);
            il.Emit(OpCodes.Box, parameter);
            il.Emit(OpCodes.Stelem_Ref);
        }

        il.Emit(OpCodes.Call, typeof(Fake).GetMethod(nameof(Call))!);

        if (method.ReturnType == typeof(void))
        {
            il.Emit(OpCodes.Pop);
        }
        else
        {
            il.Emit(OpCodes.Call, typeof(Fake).GetMethod(nameof(Cast))!.MakeGenericMethod(method.ReturnType));
        }

        il.Emit(OpCodes.Ret);
    }

    private static Type Map(Type type, Type[] generics)
    {
        if (type.IsGenericMethodParameter)
        {
            return generics[type.GenericParameterPosition];
        }

        if (type.IsByRef)
        {
            return Map(type.GetElementType()!, generics).MakeByRefType();
        }

        if (type.IsArray)
        {
            return Map(type.GetElementType()!, generics).MakeArrayType();
        }

        if (type.IsGenericType && type.ContainsGenericParameters)
        {
            return type.GetGenericTypeDefinition()
                .MakeGenericType(
                    type.GetGenericArguments().Select(argument => Map(argument, generics)).ToArray()
                );
        }

        return type;
    }
}

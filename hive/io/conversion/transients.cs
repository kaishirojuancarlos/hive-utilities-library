namespace hive.io.conversion;

using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

/// <summary>
/// Marks a field or property as transient so conversion engines that support transient metadata omit it.
/// </summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property, Inherited = true)]
public sealed class TransientAttribute: Attribute
{
	private object? defaultValueValue;

	/// <summary>
	/// Marks a member as transient and resets it to its type's default value after deserialization.
	/// </summary>
	public TransientAttribute()
	{
	}

	/// <summary>
	/// Marks a member as transient and assigns the supplied constant after deserialization.
	/// </summary>
	/// <param name="defaultValue">A constant value assignable to the marked member.</param>
	public TransientAttribute(object? defaultValue)
	{
		this.defaultValue = defaultValue;
	}

	/// <summary>
	/// Gets or sets the constant value assigned to this member after deserialization.
	/// </summary>
	/// <remarks>
	/// Attribute arguments must be compile-time constants, so use <see cref="initializer"/> for computed values.
	/// </remarks>
	public object? defaultValue
	{
		get => defaultValueValue;
		set
		{
			defaultValueValue = value;
			hasDefaultValue = true;
		}
	}
	/// <summary>
	/// Gets or sets the constant value assigned to this member after deserialization.
	/// </summary>
	/// <remarks>Use <see cref="defaultValue"/> in new code.</remarks>
	public object? DefaultValue
	{
		get => defaultValue;
		set => defaultValue = value;
	}

	/// <summary>
	/// Gets or sets the name of a parameterless method that initializes this member after deserialization.
	/// </summary>
	/// <remarks>
	/// A method may return a value assignable to the marked member, or return <see langword="void"/> and assign
	/// the member itself. Use <see langword="nameof"/> to safely reference the method.
	/// </remarks>
	public string? initializer { get; set; }

	/// <summary>
	/// Gets or sets the name of a parameterless method that initializes this member after deserialization.
	/// </summary>
	/// <remarks>Use <see cref="initializer"/> in new code.</remarks>
	public string? Initializer
	{
		get => initializer;
		set => initializer = value;
	}

	internal bool hasDefaultValue { get; private set; }
}

/// <summary>
/// Common contract for values that can participate in serialization or deserialization.
/// </summary>
public interface BaseConvertible
{
	/// <summary>
	/// Restores custom transient state after marked members have been reset to their default values.
	/// </summary>
	protected void initialiseTransients()
		=> TransientInitializers.initialise(this);

	/// <summary>
	/// Called by compatible conversion engines after this value has been deserialized.
    /// </summary>
    /// <remarks>
    /// Implementations can provide a protected parameterless method named
   	/// <c>initialiseTransients</c> to restore transient state after serialized members are populated.
   	/// </remarks>
   	void initialiseTransientsFromFramework()
   		=> initialiseTransients();
   }

/// <summary>
/// Adds a self type to the common convertible contract.
/// </summary>
/// <typeparam name="ObjectType">The implementing type.</typeparam>
public interface BaseConvertible<ObjectType>: BaseConvertible
    where ObjectType : BaseConvertible<ObjectType>
{
}

internal static class TransientInitializers
{
	public static void initialise(BaseConvertible instance)
	{
		ArgumentNullException.ThrowIfNull(instance);
		MethodInfo? initializer = instance.GetType().GetMethod(
            "initialiseTransients",
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            Type.EmptyTypes,
            modifiers: null);
      		initializer?.Invoke(instance, null);
	}

	public static void reset(object instance)
	{
		List<(MemberInfo member, TransientAttribute transient, Type memberType)> transients = [];
		foreach(MemberInfo member in instance.GetType().GetMembers(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
		{
			TransientAttribute? transient = member.GetCustomAttribute<TransientAttribute>(inherit: true);
			if(transient is null)
				continue;

			Type memberType = getMemberType(member);
			object? value = transient.hasDefaultValue ? transient.defaultValue : getDefaultValue(memberType);
			setMemberValue(instance, member, memberType, value);
			transients.Add((member, transient, memberType));
		}

		foreach((MemberInfo member, TransientAttribute transient, Type memberType) in transients)
		{
			if(!string.IsNullOrWhiteSpace(transient.initializer))
				initialiseMember(instance, member, memberType, transient.initializer);
		}
	}

	private static Type getMemberType(MemberInfo member)
		=> member switch
		{
			FieldInfo field => field.FieldType,
			PropertyInfo property when property.GetIndexParameters().Length == 0 => property.PropertyType,
			PropertyInfo => throw new InvalidOperationException("Transient indexer properties are not supported."),
			_ => throw new InvalidOperationException($"Member {member.Name} cannot be marked transient.")
		};

	private static void setMemberValue(object instance, MemberInfo member, Type memberType, object? value)
	{
		if(value is not null && !isAssignable(memberType, value.GetType()))
			throw new InvalidOperationException(
				$"Transient value of type {value.GetType()} cannot be assigned to {instance.GetType()}.{member.Name} of type {memberType}.");
		if(value is null && memberType.IsValueType && Nullable.GetUnderlyingType(memberType) is null)
			throw new InvalidOperationException(
				$"A null transient value cannot be assigned to {instance.GetType()}.{member.Name} of type {memberType}.");

		switch(member)
		{
			case FieldInfo field when !field.IsInitOnly:
				field.SetValue(instance, value);
				break;
			case FieldInfo:
				break;
			case PropertyInfo property when property.GetSetMethod(nonPublic: true) is MethodInfo setter:
				setter.Invoke(instance, [value]);
				break;
			case PropertyInfo:
				break;
		}
	}

	private static void initialiseMember(object instance, MemberInfo member, Type memberType, string initializerName)
	{
		MethodInfo initializer = findInitializer(instance.GetType(), initializerName, member.Name);
		object? value = initializer.Invoke(initializer.IsStatic ? null : instance, null);
		if(initializer.ReturnType != typeof(void))
			setMemberValue(instance, member, memberType, value);
	}

	private static MethodInfo findInitializer(Type type, string initializerName, string memberName)
	{
		for(Type? currentType = type; currentType is not null; currentType = currentType.BaseType)
		{
			MethodInfo[] matches = currentType
				.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
				.Where(method => method.Name == initializerName && method.GetParameters().Length == 0 && !method.ContainsGenericParameters)
				.ToArray();
			if(matches.Length == 1)
				return matches[0];
			if(matches.Length > 1)
				break;
		}

		throw new InvalidOperationException(
			$"Transient initializer '{initializerName}' for member '{memberName}' on {type} must identify exactly one parameterless, non-generic method.");
	}

	private static bool isAssignable(Type targetType, Type valueType)
	{
		Type? nullableType = Nullable.GetUnderlyingType(targetType);
		return targetType.IsAssignableFrom(valueType) || nullableType?.IsAssignableFrom(valueType) == true;
	}

	private static object? getDefaultValue(Type type)
		=> type.IsValueType ? Activator.CreateInstance(type) : null;
}

internal static class TransientJsonOptions
{
    public static JsonSerializerOptions withTransientSupport(JsonSerializerOptions options)
    {
        JsonSerializerOptions configured = new(options);
        IJsonTypeInfoResolver resolver = configured.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver();
        configured.TypeInfoResolver = new TransientJsonTypeInfoResolver(resolver);
        return configured;
    }
}

internal sealed class TransientJsonTypeInfoResolver(IJsonTypeInfoResolver innerResolver): IJsonTypeInfoResolver
{
    public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options)
    {
        JsonTypeInfo? typeInfo = innerResolver.GetTypeInfo(type, options);
        if(typeInfo is null)
            return null;

      		if(typeInfo.Kind == JsonTypeInfoKind.Object)
      		{
      			foreach(JsonPropertyInfo property in typeInfo.Properties)
      			{
      				if(property.AttributeProvider?.IsDefined(typeof(TransientAttribute), inherit: true) == true)
      				{
      					property.Get = null;
      					property.Set = null;
      				}
      			}

      			Action<object>? onDeserialized = typeInfo.OnDeserialized;
      			typeInfo.OnDeserialized = instance =>
      			{
      				onDeserialized?.Invoke(instance);
      				TransientInitializers.reset(instance);
      				if(instance is BaseConvertible convertible)
      					convertible.initialiseTransientsFromFramework();
      			};
      		}

        return typeInfo;
    }
}
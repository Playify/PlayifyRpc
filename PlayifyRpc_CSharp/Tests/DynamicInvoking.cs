using System.Reflection;
using PlayifyRpc;
using PlayifyRpc.Internal.Data;
using PlayifyRpc.Types;
using PlayifyRpc.Types.Data;
using PlayifyRpc.Types.Exceptions;
using PlayifyRpc.Types.Functions;

// ReSharper disable UnusedParameter.Local

namespace Tests;

public static class DynamicInvoking{
	private static class TestClass{
		public static int Func(int i)=>i;
		public static bool ObjectAutoCast(object i)=>i is int;
		public static int[] Defaults(int a,int b=1,params int[] c)=>[a,b,..c];
		public static bool Fcc(FunctionCallContext? ctx)=>ctx!=null;

		public static bool Specific(string s)=>true;

		public static bool Specific(RpcDataPrimitive s)=>false;

		[return: StringEnum]
		public static AssemblyFlags TransformerTest(AssemblyFlags x)=>x;
		
		public static Task Task1()=>Task.FromResult(123);
		public static Task<Task> Task2()=>Task.FromResult<Task>(Task.FromResult(123));
		public static Task<Task<Task>> Task3()=>Task.FromResult(Task.FromResult<Task>(Task.FromResult(123)));
		public static Task<Task> Task4()=>Task.FromResult(Task.FromException(new Exception()));
		public static Task<Task> Task5()=>Task.FromResult<Task>(Task.FromResult(Task.FromException(new Exception())));
	}

	[SetUp]
	public static void Setup(){
		Rpc.RegisterType("TestClass",typeof(TestClass));
	}

	[Test]
	public static async Task Dynamic(){
		using var _=Assert.EnterMultipleScope();
	
		Assert.That(await Rpc.CallFunction<int>("TestClass",nameof(TestClass.Func),1),Is.EqualTo(1));
		Assert.That(await Rpc.CallFunction<bool>("TestClass",nameof(TestClass.ObjectAutoCast),1),
			Is.True,"object parameters should be automatically casted to some valid primitive type instead of RpcDataPrimitive");
        Assert.That((int[])[4, 1], Is.EquivalentTo(await Rpc.CallFunction<int[]>("TestClass", nameof(TestClass.Defaults), 4)));
        Assert.That((int[])[4, 8], Is.EquivalentTo(await Rpc.CallFunction<int[]>("TestClass", nameof(TestClass.Defaults), 4, 8)));
        Assert.That((int[])[4, 2, 9], Is.EquivalentTo(await Rpc.CallFunction<int[]>("TestClass", nameof(TestClass.Defaults), 4, 2, 9)));
        Assert.That((int[])[4, 2, 4, 5], Is.EquivalentTo(await Rpc.CallFunction<int[]>("TestClass", nameof(TestClass.Defaults), 4, 2, 4, 5)));
		Assert.That(await Rpc.CallFunction<bool>("TestClass",nameof(TestClass.Fcc)),Is.True,nameof(FunctionCallContext)+" arguments should be auto filled in");
		Assert.That(await Rpc.CallFunction<bool>("TestClass",nameof(TestClass.Specific),""),Is.True,"specific types should be prefered over RpcDataPrimitive arguments");
		Assert.That(await Rpc.CallFunction<object>("TestClass",nameof(TestClass.TransformerTest),AssemblyFlags.PublicKey),Is.EqualTo(nameof(AssemblyFlags.PublicKey)));
		Assert.That(await Rpc.CallFunction<object>("TestClass",nameof(TestClass.Task1)),Is.Null,"methods returning Task should not return a value");
		Assert.That(await Rpc.CallFunction<object>("TestClass",nameof(TestClass.Task2)),Is.Null,"methods returning Task<Task> should not return a value");
		Assert.That(await Rpc.CallFunction<object>("TestClass",nameof(TestClass.Task3)),Is.Null,"methods returning Task<Task<Task>> should not return a value");
		await Assert.ThrowsAsync<RpcException>(async ()=>await Rpc.CallFunction<object>("TestClass",nameof(TestClass.Task4)),
			"methods returning Task<Task> should await those 2 tasks, not fewer");
		await Assert.DoesNotThrowAsync(async ()=>await Rpc.CallFunction<object>("TestClass",nameof(TestClass.Task5)),
			"methods returning Task<Task> should only await those 2 tasks, not any deeper");

		dynamic obj=Rpc.CreateObject("TestClass");
		var func=obj.Func;
		RpcFunction __=obj.Func;
		Assert.That(obj, Is.InstanceOf<RpcObject>());
		Assert.That(func, Is.InstanceOf<RpcFunction>());
		Assert.Equals(1,await obj.Func<int>(1));
	}

	[Test]
	public static async Task Exceptions(){
		using var _=Assert.EnterMultipleScope();
		
        Assert.That((await Assert.ThrowsAsync<RpcException>(() => Rpc.CallLocal(() => throw new Exception()).ToTask()))!.StackTrace,
	        Does.Not.Contain("Invoker."));
	}
}
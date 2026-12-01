namespace hive.io.conversion.cryptography;

using System.Security.Cryptography;
using System.Text;
using hive.io.conversion;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Paddings;
using Org.BouncyCastle.Crypto.Parameters;

/// <summary>
/// A byte-array-capable engine that encrypts and decrypts byte data.
/// </summary>
/// <remarks>
/// Object conversion methods are supplied by <see cref="CryptographicEngineBase"/> and use CBOR
/// before encryption and after decryption. Implementations should authenticate ciphertext and must
/// not modify the input arrays.
/// </remarks>
public interface CryptographicEngine : ByteArrayCapableEngine<byte[]>
{
	/// <summary>Encrypts the supplied plaintext bytes.</summary>
	/// <param name="data">The plaintext.</param>
	/// <returns>The encrypted representation.</returns>
	byte[] encrypt(byte[] data);

	/// <summary>Decrypts the supplied encrypted bytes.</summary>
	/// <param name="data">The encrypted representation.</param>
	/// <returns>The plaintext.</returns>
	byte[] decrypt(byte[] data);
}

/// <summary>
/// Provides CBOR object conversion for cryptographic byte-transform engines.
/// </summary>
public abstract class CryptographicEngineBase : CryptographicEngine
{
	/// <inheritdoc />
	public abstract byte[] encrypt(byte[] data);

	/// <inheritdoc />
	public abstract byte[] decrypt(byte[] data);

	/// <inheritdoc />
	public byte[] serialise<ObjectType>(ObjectType instance)
		where ObjectType : Serialisable<ObjectType>
		=> serialiseToBytes(instance, Encoding.UTF8);

	/// <inheritdoc />
	public ObjectType deserialise<ObjectType>(byte[] data)
		where ObjectType : Deserialisable<ObjectType>
		=> deserialiseFromBytes<ObjectType>(data, Encoding.UTF8);

	/// <inheritdoc />
	public byte[] serialiseToBytes<ObjectType>(ObjectType instance, Encoding encoding)
		where ObjectType : Serialisable<ObjectType>
	{
		ArgumentNullException.ThrowIfNull(encoding);
		return encrypt(new CborEngine().serialiseToBytes(instance, encoding));
	}

	/// <inheritdoc />
	public ObjectType deserialiseFromBytes<ObjectType>(byte[] data, Encoding encoding)
		where ObjectType : Deserialisable<ObjectType>
	{
		ArgumentNullException.ThrowIfNull(data);
		ArgumentNullException.ThrowIfNull(encoding);
		return new CborEngine().deserialiseFromBytes<ObjectType>(decrypt(data), encoding);
	}
}

/// <summary>
/// Encrypts byte arrays with AES in Galois/Counter Mode (GCM).
/// </summary>
/// <remarks>
/// A fresh random nonce and an authentication tag are included in each result. Keys must be 16, 24,
/// or 32 bytes; provide a securely generated key, not a password.
/// </remarks>
public sealed class AesCryptographicEngine : CryptographicEngineBase
{
	private static readonly byte[] formatHeader = "HAE1"u8.ToArray();
	private const int nonceSize = 12;
	private const int tagSize = 16;
	private readonly byte[] key;

	/// <summary>Creates an AES-GCM engine with a copied AES key.</summary>
	/// <param name="key">A 16-, 24-, or 32-byte AES key.</param>
	/// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
	/// <exception cref="ArgumentException">The key length is not valid for AES.</exception>
	public AesCryptographicEngine(byte[] key)
	{
		ArgumentNullException.ThrowIfNull(key);
		if(key.Length is not (16 or 24 or 32))
			throw new ArgumentException("AES keys must contain 16, 24, or 32 bytes.", nameof(key));

		this.key = key.ToArray();
	}

	/// <inheritdoc />
	public override byte[] encrypt(byte[] data)
	{
		ArgumentNullException.ThrowIfNull(data);
		byte[] encrypted = new byte[formatHeader.Length + nonceSize + data.Length + tagSize];
		formatHeader.CopyTo(encrypted, 0);

		Span<byte> nonce = encrypted.AsSpan(formatHeader.Length, nonceSize);
		RandomNumberGenerator.Fill(nonce);
		Span<byte> ciphertext = encrypted.AsSpan(formatHeader.Length + nonceSize, data.Length);
		Span<byte> tag = encrypted.AsSpan(formatHeader.Length + nonceSize + data.Length, tagSize);
		using AesGcm aes = new(this.key, tagSize);
		aes.Encrypt(nonce, data, ciphertext, tag, formatHeader);
		return encrypted;
	}

	/// <inheritdoc />
	public override byte[] decrypt(byte[] data)
	{
		ArgumentNullException.ThrowIfNull(data);
		int minimumLength = formatHeader.Length + nonceSize + tagSize;
		if(data.Length < minimumLength || !data.AsSpan(0, formatHeader.Length).SequenceEqual(formatHeader))
			throw new CryptographicException("The input is not a supported AES-GCM payload.");

		int ciphertextOffset = formatHeader.Length + nonceSize;
		int ciphertextLength = data.Length - ciphertextOffset - tagSize;
		byte[] plaintext = new byte[ciphertextLength];
		using AesGcm aes = new(this.key, tagSize);
		aes.Decrypt(
			data.AsSpan(formatHeader.Length, nonceSize),
			data.AsSpan(ciphertextOffset, ciphertextLength),
			data.AsSpan(ciphertextOffset + ciphertextLength, tagSize),
			plaintext,
			formatHeader);
		return plaintext;
	}
}

/// <summary>
/// Encrypts byte arrays with ChaCha20-Poly1305 authenticated encryption.
/// </summary>
/// <remarks>
/// A fresh random nonce and an authentication tag are included in each result. The key must contain
/// 32 securely generated bytes; provide key material, not a password.
/// </remarks>
public sealed class ChaCha20Poly1305CryptographicEngine : CryptographicEngineBase
{
	private static readonly byte[] formatHeader = "HCP1"u8.ToArray();
	private const int nonceSize = 12;
	private const int tagSize = 16;
	private readonly byte[] key;

	/// <summary>Creates a ChaCha20-Poly1305 engine with a copied key.</summary>
	/// <param name="key">A 32-byte ChaCha20-Poly1305 key.</param>
	/// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
	/// <exception cref="ArgumentException">The key length is not 32 bytes.</exception>
	public ChaCha20Poly1305CryptographicEngine(byte[] key)
	{
		ArgumentNullException.ThrowIfNull(key);
		if(key.Length != 32)
			throw new ArgumentException("ChaCha20-Poly1305 keys must contain 32 bytes.", nameof(key));

		this.key = key.ToArray();
	}

	/// <inheritdoc />
	public override byte[] encrypt(byte[] data)
	{
		ArgumentNullException.ThrowIfNull(data);
		byte[] encrypted = new byte[formatHeader.Length + nonceSize + data.Length + tagSize];
		formatHeader.CopyTo(encrypted, 0);

		Span<byte> nonce = encrypted.AsSpan(formatHeader.Length, nonceSize);
		RandomNumberGenerator.Fill(nonce);
		Span<byte> ciphertext = encrypted.AsSpan(formatHeader.Length + nonceSize, data.Length);
		Span<byte> tag = encrypted.AsSpan(formatHeader.Length + nonceSize + data.Length, tagSize);
		using System.Security.Cryptography.ChaCha20Poly1305 chacha = new(key);
		chacha.Encrypt(nonce, data, ciphertext, tag, formatHeader);
		return encrypted;
	}

	/// <inheritdoc />
	public override byte[] decrypt(byte[] data)
	{
		ArgumentNullException.ThrowIfNull(data);
		int minimumLength = formatHeader.Length + nonceSize + tagSize;
		if(data.Length < minimumLength || !data.AsSpan(0, formatHeader.Length).SequenceEqual(formatHeader))
			throw new CryptographicException("The input is not a supported ChaCha20-Poly1305 payload.");

		int ciphertextOffset = formatHeader.Length + nonceSize;
		int ciphertextLength = data.Length - ciphertextOffset - tagSize;
		byte[] plaintext = new byte[ciphertextLength];
		using System.Security.Cryptography.ChaCha20Poly1305 chacha = new(key);
		chacha.Decrypt(
			data.AsSpan(formatHeader.Length, nonceSize),
			data.AsSpan(ciphertextOffset, ciphertextLength),
			data.AsSpan(ciphertextOffset + ciphertextLength, tagSize),
			plaintext,
			formatHeader);
		return plaintext;
	}
}

/// <summary>
/// Encrypts byte arrays with Blowfish in CBC mode and authenticates the result with HMAC-SHA-256.
/// </summary>
/// <remarks>
/// Blowfish has a 64-bit block size and is retained for compatibility and composition only. Prefer
/// <see cref="AesCryptographicEngine"/> for new data. Each payload includes a random salt and IV;
/// the supplied key must contain 4 through 56 bytes and should be securely generated.
/// </remarks>
[Obsolete("Blowfish is deprecated and retained only for compatibility/testing. Prefer AES-GCM.")]
public sealed class BlowfishCryptographicEngine : CryptographicEngineBase
{
	private static readonly byte[] formatHeader = "HBF1"u8.ToArray();
	private static readonly byte[] keyDerivationInfo = "hive/cryptography/blowfish/v1"u8.ToArray();
	private const int saltSize = 16;
	private const int ivSize = 8;
	private const int blockSize = 8;
	private const int macSize = 32;
	private const int encryptionKeySize = 32;
	private readonly byte[] key;

	/// <summary>Creates a Blowfish engine with a copied key.</summary>
	/// <param name="key">A 4- through 56-byte Blowfish key.</param>
	/// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
	/// <exception cref="ArgumentException">The key length is outside the Blowfish range.</exception>
	public BlowfishCryptographicEngine(byte[] key)
	{
		ArgumentNullException.ThrowIfNull(key);
		if(key.Length is < 4 or > 56)
			throw new ArgumentException("Blowfish keys must contain between 4 and 56 bytes.", nameof(key));

		this.key = key.ToArray();
	}

	/// <inheritdoc />
	public override byte[] encrypt(byte[] data)
	{
		ArgumentNullException.ThrowIfNull(data);
		byte[] salt = RandomNumberGenerator.GetBytes(saltSize);
		byte[] iv = RandomNumberGenerator.GetBytes(ivSize);
		byte[] keyMaterial = deriveKeyMaterial(salt);
		try
		{
			byte[] ciphertext = transform(data, 0, data.Length, keyMaterial.AsSpan(0, encryptionKeySize), iv, encrypting: true);
			int macOffset = formatHeader.Length + saltSize + ivSize + ciphertext.Length;
			byte[] encrypted = new byte[macOffset + macSize];
			formatHeader.CopyTo(encrypted, 0);
			salt.CopyTo(encrypted, formatHeader.Length);
			iv.CopyTo(encrypted, formatHeader.Length + saltSize);
			ciphertext.CopyTo(encrypted, formatHeader.Length + saltSize + ivSize);
			HMACSHA256.HashData(keyMaterial.AsSpan(encryptionKeySize, encryptionKeySize), encrypted.AsSpan(0, macOffset))
				.CopyTo(encrypted.AsSpan(macOffset));
			return encrypted;
		}
		finally
		{
			CryptographicOperations.ZeroMemory(keyMaterial);
		}
	}

	/// <inheritdoc />
	public override byte[] decrypt(byte[] data)
	{
		ArgumentNullException.ThrowIfNull(data);
		int ciphertextOffset = formatHeader.Length + saltSize + ivSize;
		int macOffset = data.Length - macSize;
		if(data.Length < ciphertextOffset + blockSize + macSize
			|| !data.AsSpan(0, formatHeader.Length).SequenceEqual(formatHeader))
			throw new CryptographicException("The input is not a supported Blowfish payload.");

		int ciphertextLength = macOffset - ciphertextOffset;
		if(ciphertextLength < blockSize || ciphertextLength % blockSize != 0)
			throw new CryptographicException("The Blowfish payload has an invalid ciphertext length.");

		ReadOnlySpan<byte> salt = data.AsSpan(formatHeader.Length, saltSize);
		ReadOnlySpan<byte> iv = data.AsSpan(formatHeader.Length + saltSize, ivSize);
		byte[] keyMaterial = deriveKeyMaterial(salt);
		try
		{
			byte[] expectedMac = HMACSHA256.HashData(
				keyMaterial.AsSpan(encryptionKeySize, encryptionKeySize),
				data.AsSpan(0, macOffset));
			if(!CryptographicOperations.FixedTimeEquals(expectedMac, data.AsSpan(macOffset, macSize)))
				throw new CryptographicException("The Blowfish payload failed authentication.");

			return transform(
				data,
				ciphertextOffset,
				ciphertextLength,
				keyMaterial.AsSpan(0, encryptionKeySize),
				iv,
				encrypting: false);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(keyMaterial);
		}
	}

	private byte[] deriveKeyMaterial(ReadOnlySpan<byte> salt)
	{
		byte[] keyMaterial = new byte[encryptionKeySize * 2];
		HKDF.DeriveKey(HashAlgorithmName.SHA256, key, keyMaterial, salt, keyDerivationInfo);
		return keyMaterial;
	}

	private static byte[] transform(
		byte[] data,
		int offset,
		int count,
		ReadOnlySpan<byte> encryptionKey,
		ReadOnlySpan<byte> iv,
		bool encrypting)
	{
		byte[] cipherKey = encryptionKey.ToArray();
		try
		{
			PaddedBufferedBlockCipher cipher = new(
				new CbcBlockCipher(new BlowfishEngine()),
				new Pkcs7Padding());
			cipher.Init(encrypting, new ParametersWithIV(new KeyParameter(cipherKey), iv.ToArray()));
			byte[] output = new byte[cipher.GetOutputSize(count)];
			int processed = cipher.ProcessBytes(data, offset, count, output, 0);
			int final = cipher.DoFinal(output, processed);
			Array.Resize(ref output, processed + final);
			return output;
		}
		catch(InvalidCipherTextException exception)
		{
			throw new CryptographicException("The Blowfish payload could not be decrypted.", exception);
		}
		finally
		{
			CryptographicOperations.ZeroMemory(cipherKey);
		}
	}
}

/// <summary>
/// Applies a sequence of cryptographic engines in order when encrypting and in reverse order when decrypting.
/// </summary>
/// <remarks>
/// The engine sequence is copied at construction and cannot be changed afterwards. Nested sequential
/// engines are supported. Each supplied engine remains caller-owned.
/// </remarks>
public class SequentialCryptographicEngine : CryptographicEngineBase
{
	/// <summary>Creates a pipeline from the supplied engines.</summary>
	/// <param name="engines">The encryption order; decryption uses the reverse order.</param>
	/// <exception cref="ArgumentNullException"><paramref name="engines"/> or one of its members is null.</exception>
	/// <exception cref="ArgumentException">The sequence is empty.</exception>
	public SequentialCryptographicEngine(params CryptographicEngine[] engines)
		: this((IEnumerable<CryptographicEngine>)engines)
	{
	}

	/// <summary>Creates a pipeline from an enumerable of engines.</summary>
	/// <param name="engines">The encryption order; decryption uses the reverse order.</param>
	/// <exception cref="ArgumentNullException"><paramref name="engines"/> or one of its members is null.</exception>
	/// <exception cref="ArgumentException">The sequence is empty.</exception>
	public SequentialCryptographicEngine(IEnumerable<CryptographicEngine> engines)
	{
		ArgumentNullException.ThrowIfNull(engines);
		CryptographicEngine[] pipeline = engines.ToArray();
		if(pipeline.Length == 0)
			throw new ArgumentException("A cryptographic sequence must contain at least one engine.", nameof(engines));
		if(pipeline.Any(engine => engine is null))
			throw new ArgumentException("A cryptographic sequence cannot contain a null engine.", nameof(engines));

		this.engines = Array.AsReadOnly(pipeline);
	}

	/// <summary>Gets the engines in encryption order.</summary>
	public IReadOnlyList<CryptographicEngine> engines { get; }

	/// <inheritdoc />
	public override byte[] encrypt(byte[] data)
	{
		ArgumentNullException.ThrowIfNull(data);
		byte[] result = data.ToArray();
		foreach(CryptographicEngine engine in engines)
			result = engine.encrypt(result)
				?? throw new InvalidDataException("A cryptographic engine returned null encrypted data.");
		return result;
	}

	/// <inheritdoc />
	public override byte[] decrypt(byte[] data)
	{
		ArgumentNullException.ThrowIfNull(data);
		byte[] result = data.ToArray();
		for(int index = engines.Count - 1; index >= 0; index--)
			result = engines[index].decrypt(result)
				?? throw new InvalidDataException("A cryptographic engine returned null decrypted data.");
		return result;
	}
}

/// <summary>
/// Encrypts with AES-GCM, then ChaCha20-Poly1305, then AES-GCM; decryption reverses that order.
/// </summary>
/// <remarks>
/// The master-key constructor derives independent 256-bit stage keys with HKDF-SHA-256. Supply
/// securely generated key material, not a password. Combining authenticated ciphers adds overhead
/// and is not a substitute for sound key management; AES-GCM alone is generally sufficient.
/// </remarks>
public sealed class TitanCryptographicEngine : SequentialCryptographicEngine
{
	/// <summary>Creates Titan with three independently derived stage keys.</summary>
	/// <param name="masterKey">At least 32 bytes of securely generated key material.</param>
	/// <exception cref="ArgumentNullException"><paramref name="masterKey"/> is <see langword="null"/>.</exception>
	/// <exception cref="ArgumentException">The master key contains fewer than 32 bytes.</exception>
	public TitanCryptographicEngine(byte[] masterKey)
		: base(createEngines(masterKey))
	{
	}

	/// <summary>Creates Titan with separately supplied keys for each stage.</summary>
	/// <param name="firstAesKey">A 16-, 24-, or 32-byte AES key.</param>
	/// <param name="chachaKey">A 32-byte ChaCha20-Poly1305 key.</param>
	/// <param name="finalAesKey">A 16-, 24-, or 32-byte AES key.</param>
	public TitanCryptographicEngine(byte[] firstAesKey, byte[] chachaKey, byte[] finalAesKey)
		: base(new CryptographicEngine[]
		{
			new AesCryptographicEngine(firstAesKey),
			new ChaCha20Poly1305CryptographicEngine(chachaKey),
			new AesCryptographicEngine(finalAesKey)
		})
	{
	}

	private static CryptographicEngine[] createEngines(byte[] masterKey)
	{
		ArgumentNullException.ThrowIfNull(masterKey);
		if(masterKey.Length < 32)
			throw new ArgumentException("Titan requires at least 32 bytes of master key material.", nameof(masterKey));

		byte[][] stageKeys = new byte[3][];
		try
		{
			stageKeys[0] = deriveStageKey(masterKey, "hive/cryptography/titan/aes-first/v1"u8);
			stageKeys[1] = deriveStageKey(masterKey, "hive/cryptography/titan/chacha/v1"u8);
			stageKeys[2] = deriveStageKey(masterKey, "hive/cryptography/titan/aes-final/v1"u8);
			return
			[
				new AesCryptographicEngine(stageKeys[0]),
				new ChaCha20Poly1305CryptographicEngine(stageKeys[1]),
				new AesCryptographicEngine(stageKeys[2])
			];
		}
		finally
		{
			foreach(byte[]? stageKey in stageKeys)
				if(stageKey is not null)
					CryptographicOperations.ZeroMemory(stageKey);
		}
	}

	private static byte[] deriveStageKey(byte[] masterKey, ReadOnlySpan<byte> info)
	{
		byte[] stageKey = new byte[32];
		HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, stageKey, ReadOnlySpan<byte>.Empty, info);
		return stageKey;
	}
}
